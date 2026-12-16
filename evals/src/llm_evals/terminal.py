"""The short summary printed after a run."""

from collections.abc import Sequence

from llm_evals import text
from llm_evals.analysis import Analysis, Comparison
from llm_evals.store import Run


def print_summary(run: Run, analysis: Analysis) -> None:
    suite = run.suite
    if run.is_mock:
        print(f"\n*** {text.MOCK_NOTICE} ***")
    print(f"\n{suite.name}: {len(suite.cases)} cases, {run.trials} trials each")
    if run.stopped:
        print(f"INCOMPLETE. {run.stopped}")
    print()
    print_table(
        ["model", "passed", "95% interval", "cost per 1,000", "median", "p95", "problems"],
        [
            [
                text.display_name(m.model.name, run.is_mock),
                text.percent(m.pass_rate),
                text.percent_range(m.pass_interval),
                text.money(m.cost_per_thousand),
                text.milliseconds(m.latency_median),
                text.milliseconds(m.latency_p95),
                problems(m.refusals, m.truncated, m.errors, m.not_run, m.unknown_costs),
            ]
            for m in analysis.models
        ],
    )
    for comparison in analysis.comparisons:
        print_comparison(comparison, run.is_mock)
    for judge in analysis.judge:
        print(
            f"\nJudge, {text.display_name(judge.candidate, run.is_mock)}: "
            f"{judge.candidate_wins} better, {judge.baseline_wins} worse, {judge.ties} ties, "
            f"{judge.unusable + judge.errors} without a result. Not part of the verdict."
        )
        for warning in judge.warnings:
            print(f"  Caution: {warning}")
    total = f"\nCounted against --max-cost: {text.money(analysis.charged)}"
    if analysis.judge:
        total += f", of which the judge {text.money(analysis.judge_cost)}"
    print(total)


def print_comparison(comparison: Comparison, is_mock: bool) -> None:
    candidate = text.display_name(comparison.candidate, is_mock)
    print(f"\n{candidate} instead of {comparison.baseline}: {text.VERDICTS[comparison.verdict]}")
    print(f"  {comparison.reason}")
    print(
        f"  Quality {text.points(comparison.drop)} "
        f"({text.points_range(comparison.difference)}, {comparison.confidence:.1%} confidence, "
        f"{comparison.cases} cases, {comparison.pairs} pairs)"
    )
    print(f"  {text.saving(comparison.saving, comparison.saving_interval)}")


def problems(refusals: int, truncated: int, errors: int, not_run: int, unknown_costs: int) -> str:
    counts = {
        "refused": refusals,
        "cut off": truncated,
        "failed": errors,
        "not run": not_run,
        "cost unknown": unknown_costs,
    }
    return ", ".join(f"{count} {name}" for name, count in counts.items() if count) or "none"


def print_table(head: Sequence[str], rows: Sequence[Sequence[str]]) -> None:
    widths = [max(len(row[i]) for row in (head, *rows)) for i in range(len(head))]
    for row in (head, ["-" * w for w in widths], *rows):
        print(
            "  ".join(cell.ljust(width) for cell, width in zip(row, widths, strict=True)).rstrip()
        )
