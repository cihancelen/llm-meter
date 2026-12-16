"""The command line: run, report, compare and demo."""

import argparse
import asyncio
import os
import sys
from collections.abc import Sequence
from datetime import UTC, datetime
from decimal import Decimal, InvalidOperation
from pathlib import Path

import httpx

from llm_evals import text
from llm_evals.analysis import analyse, answers_by_model, compare
from llm_evals.cost_limit import CostLimit
from llm_evals.demo import DemoGateway
from llm_evals.errors import EvalError, StopRun
from llm_evals.gateway import GatewayClient
from llm_evals.pricing import PriceBook
from llm_evals.report import write_report
from llm_evals.runner import Plan, Runner, make_plan
from llm_evals.stats import adjusted_confidence, smallest_provable_margin
from llm_evals.store import Run, RunStore
from llm_evals.suite import Suite, load_suite
from llm_evals.terminal import print_comparison, print_summary

PROJECT = Path(__file__).resolve().parents[2]
DEFAULT_PRICES = PROJECT.parent / "src/LlmMeter.Gateway/Pricing/pricing.json"
EXAMPLE_SUITE = PROJECT / "suites/bug-triage.toml"
RUNS = Path("runs")

EXIT_OK, EXIT_ERROR, EXIT_STOPPED, EXIT_INTERRUPTED = 0, 2, 3, 130


def main(argv: Sequence[str] | None = None) -> int:
    args = _parser().parse_args(argv)
    try:
        result: int = args.handler(args)
        return result
    except EvalError as error:
        print(f"error: {error}", file=sys.stderr)
        return EXIT_ERROR


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="llm-evals", description=__doc__)
    commands = parser.add_subparsers(required=True, metavar="command")

    run = commands.add_parser("run", help="run a suite through the gateway")
    run.add_argument("suite", type=Path, help="path of a suite .toml file")
    run.add_argument(
        "--max-cost",
        type=_usd,
        metavar="USD",
        help="hard spending limit for the whole run, required unless --dry-run",
    )
    run.add_argument("--dry-run", action="store_true", help="show the plan and send nothing")
    run.add_argument("--judge", action="store_true", help="also ask the suite's LLM judge")
    run.add_argument("--trials", type=_positive, help="override the number of trials")
    run.add_argument("--concurrency", type=_positive, default=4, help="parallel calls (4)")
    run.add_argument("--out", type=Path, help="directory for the results (runs/<suite>-<time>)")
    run.add_argument("--resume", type=Path, metavar="RUN", help="continue this run directory")
    run.add_argument("--pricing", type=Path, default=DEFAULT_PRICES, help="the price file")
    run.set_defaults(handler=_run)

    report = commands.add_parser("report", help="write the HTML report of a run again")
    report.add_argument("run", type=Path, help="run directory")
    report.set_defaults(handler=_report)

    comparison = commands.add_parser("compare", help="compare two models, also across two runs")
    comparison.add_argument("baseline_run", type=Path)
    comparison.add_argument("candidate_run", type=Path, nargs="?", help="default: the same run")
    comparison.add_argument("--baseline", help="model name (default: the suite's baseline)")
    comparison.add_argument("--candidate", required=True, help="model name")
    comparison.set_defaults(handler=_compare)

    demo = commands.add_parser("demo", help="see a report without a gateway, keys or cost")
    demo.add_argument("--suite", type=Path, default=EXAMPLE_SUITE)
    demo.add_argument("--judge", action="store_true")
    demo.add_argument("--out", type=Path)
    demo.add_argument("--pricing", type=Path, default=DEFAULT_PRICES)
    demo.set_defaults(handler=_demo)
    return parser


def _run(args: argparse.Namespace) -> int:
    suite = load_suite(args.suite)
    prices = PriceBook.load(args.pricing)
    if args.judge and suite.judge is None:
        raise EvalError("--judge needs a [judge] section in the suite.")
    if args.resume and args.out:
        raise EvalError("Use either --resume or --out.")

    previous = _load_previous(args.resume, suite, args.trials) if args.resume else None
    trials: int = previous.trials if previous else args.trials or suite.trials
    plan = make_plan(suite, prices, trials, judge=args.judge, run=previous)
    _print_plan(suite, trials, plan, prices, previous)
    if args.dry_run:
        print("\nDry run: nothing was sent.")
        return EXIT_OK

    if args.max_cost is None:
        raise EvalError("--max-cost is required, for example --max-cost 0.50")
    already_spent = previous.charged if previous else Decimal(0)
    if already_spent + plan.cost > args.max_cost:
        print(f"Note: the run may stop at the limit of ${args.max_cost} before it is complete.")

    key = os.environ.get("LLM_METER_KEY")
    if not key:
        raise EvalError("Set LLM_METER_KEY to the key of an app in LLM Meter, not a provider key.")
    base_url = os.environ.get("LLM_METER_URL", "http://localhost:5140")
    directory = args.resume or args.out or _new_directory(suite)
    store = (
        RunStore(directory)
        if previous
        else RunStore.create(directory, suite, trials, prices.version)
    )
    return _execute(
        suite, trials, prices, store, args.max_cost, already_spent, base_url, key,
        judge=args.judge, concurrency=args.concurrency,
    )  # fmt: skip


def _demo(args: argparse.Namespace) -> int:
    suite = load_suite(args.suite)
    if args.judge and suite.judge is None:
        raise EvalError("--judge needs a [judge] section in the suite.")
    prices = PriceBook.load(args.pricing)
    store = RunStore.create(
        args.out or _new_directory(suite, "demo-"), suite, suite.trials, prices.version
    )
    return _execute(
        suite, suite.trials, prices, store, Decimal(1000), Decimal(0), "http://demo", "demo",
        judge=args.judge, concurrency=4, transport=DemoGateway(suite),
    )  # fmt: skip


def _execute(
    suite: Suite,
    trials: int,
    prices: PriceBook,
    store: RunStore,
    max_cost: Decimal,
    already_spent: Decimal,
    base_url: str,
    key: str,
    *,
    judge: bool,
    concurrency: int,
    transport: httpx.AsyncBaseTransport | None = None,
) -> int:
    async def work() -> StopRun | None:
        async with GatewayClient(base_url, key, suite.feature, transport=transport) as client:
            runner = Runner(
                suite,
                trials,
                prices,
                client,
                store,
                CostLimit(max_cost, already_spent),
                concurrency=concurrency,
                on_progress=_show_progress,
            )
            return await runner.run(judge=judge)

    print()
    try:
        stop = asyncio.run(work())
    except KeyboardInterrupt:
        store.stopped("interrupted", "The run was interrupted.")
        print(f"\nInterrupted. Finished calls are saved. Continue with --resume {store.directory}")
        return EXIT_INTERRUPTED

    run = store.read()
    analysis = analyse(run)
    print_summary(run, analysis)
    print(f"Report: {write_report(run, analysis)}")
    if stop:
        print(f"\nStopped early ({stop.code}). Continue with --resume {store.directory}")
        return EXIT_STOPPED
    return EXIT_OK


def _report(args: argparse.Namespace) -> int:
    run = RunStore(args.run).read()
    analysis = analyse(run)
    print_summary(run, analysis)
    print(f"Report: {write_report(run, analysis)}")
    return EXIT_OK


def _compare(args: argparse.Namespace) -> int:
    first = RunStore(args.baseline_run).read()
    second = RunStore(args.candidate_run).read() if args.candidate_run else first
    if first.is_mock != second.is_mock:
        raise EvalError(
            "One of these runs holds mock output. It cannot be compared with a real one."
        )
    baseline = args.baseline or first.suite.baseline
    for run, name in ((first, baseline), (second, args.candidate)):
        if name not in (names := [m.name for m in run.suite.models]):
            raise EvalError(f"{run.path} has no model '{name}'. It has {', '.join(names)}.")

    # Only cases that did not change can be paired. The fingerprint covers prompt and graders.
    prints = {c.id: c.fingerprint for c in second.suite.cases}
    shared = {c.id for c in first.suite.cases if prints.get(c.id) == c.fingerprint}
    skipped = len({c.id for c in first.suite.cases} | prints.keys()) - len(shared)
    if skipped:
        print(f"{skipped} cases are left out, because they are not identical in both runs.")
    if first is not second:
        print("These runs happened at different times, so compare their latency with care.")

    trials = min(first.trials, second.trials)
    sides = [
        {
            key: answer
            for key, answer in answers_by_model(run)[name].items()
            if key[0] in shared and key[1] <= trials
        }
        for run, name in ((first, baseline), (second, args.candidate))
    ]
    if first.is_mock:
        print(f"*** {text.MOCK_NOTICE} ***")
    suite = first.suite
    print_comparison(
        compare(
            baseline,
            sides[0],
            args.candidate,
            sides[1],
            planned_pairs=len(shared) * trials,
            margin=suite.margin,
            min_cases=suite.min_cases,
            confidence=adjusted_confidence(1),
            seed=suite.seed,
        ),
        first.is_mock,
    )
    return EXIT_OK


def _load_previous(directory: Path, suite: Suite, trials: int | None) -> Run:
    run = RunStore(directory).read()
    if run.suite.hash != suite.hash:
        raise EvalError(
            f"The suite has changed since {directory} was started. Old and new answers cannot be "
            "mixed. Start a new run, or undo the change."
        )
    if trials and trials != run.trials:
        raise EvalError(f"{directory} was started with {run.trials} trials.")
    return run


def _print_plan(
    suite: Suite, trials: int, plan: Plan, prices: PriceBook, previous: Run | None
) -> None:
    print(f"{suite.name}: {len(suite.cases)} cases x {trials} trials x {len(suite.models)} models")
    if previous:
        print(f"Resuming {previous.path}, which has used {text.money(previous.charged)} so far.")
    print(
        f"Answers to get: {plan.answer_calls}, at most about {text.money(plan.answer_cost)} "
        f"(every answer at its limit of {suite.max_output_tokens} tokens)"
    )
    if plan.judge_calls:
        print(f"Judge calls:    {plan.judge_calls}, at most about {text.money(plan.judge_cost)}")
    print(f"One call reserves up to {text.money(plan.dearest_call)}. Prices: {prices.version}.")

    best = smallest_provable_margin(
        len(suite.cases),
        confidence=adjusted_confidence(len(suite.candidates)),
        seed=suite.seed,
    )
    if best > suite.margin:
        print(
            f"Note: {len(suite.cases)} cases are too few to show that quality holds within "
            f"{suite.margin * 100:g} points. Even without a single difference the interval would "
            f"reach {best * 100:.0f} points. The run can still reveal a large drop."
        )


def _show_progress(done: int, total: int, spent: Decimal) -> None:
    if sys.stderr.isatty():
        print(f"\r{done}/{total} calls, {text.money(spent)}", end="", file=sys.stderr, flush=True)
        if done == total:
            print(file=sys.stderr)


def _new_directory(suite: Suite, prefix: str = "") -> Path:
    safe = "".join(c if c.isalnum() or c in "-_" else "-" for c in suite.name)
    return RUNS / f"{prefix}{safe}-{datetime.now(UTC):%Y%m%d-%H%M%S}"


def _usd(value: str) -> Decimal:
    try:
        amount = Decimal(value)
    except InvalidOperation:
        raise argparse.ArgumentTypeError(f"{value!r} is not an amount in USD") from None
    if not amount.is_finite() or amount <= 0:
        raise argparse.ArgumentTypeError("use an amount above 0")
    return amount


def _positive(value: str) -> int:
    if not value.isdecimal() or int(value) < 1:
        raise argparse.ArgumentTypeError("use a whole number above 0")
    return int(value)
