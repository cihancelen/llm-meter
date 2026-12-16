"""Runs a suite: plans the calls, sends them with bounded concurrency and records every result."""

import asyncio
import uuid
from collections.abc import Awaitable, Callable, Iterable
from dataclasses import asdict, dataclass
from decimal import Decimal
from functools import partial

from llm_evals.cost_limit import CostLimit
from llm_evals.errors import CallFailed, StopRun
from llm_evals.gateway import GatewayClient, encode
from llm_evals.graders import Grade
from llm_evals.judge import SYSTEM as JUDGE_SYSTEM
from llm_evals.judge import build_prompt, read_verdict, shown_first
from llm_evals.pricing import PriceBook, UnknownPrice
from llm_evals.providers import Answer, BadResponse, build_body, parse_answer
from llm_evals.store import AnswerRecord, CallResult, JudgementRecord, Run, RunStore
from llm_evals.suite import Case, JudgeSpec, Model, Suite

Job = Callable[[], Awaitable[None]]


@dataclass(frozen=True)
class Plan:
    """What is left to do, and what it costs if every answer uses its full output limit."""

    answer_calls: int
    answer_cost: Decimal
    judge_calls: int
    judge_cost: Decimal
    dearest_call: Decimal
    """The largest amount a single call has to reserve."""

    @property
    def cost(self) -> Decimal:
        return self.answer_cost + self.judge_cost


def make_plan(
    suite: Suite, prices: PriceBook, trials: int, *, judge: bool, run: Run | None
) -> Plan:
    """Raises UnknownPrice before anything is sent if a model has no price."""
    answer_calls = judge_calls = 0
    answer_cost = judge_cost = dearest = Decimal(0)
    for model in suite.models:
        for case in suite.cases:
            size = len(encode(build_body(model, suite.system, case.input, suite.max_output_tokens)))
            estimate = prices.estimate(model.provider, model.id, size, suite.max_output_tokens)
            bound = prices.upper_bound(model.provider, model.id, size, suite.max_output_tokens)
            dearest = max(dearest, bound)
            open_trials = sum(
                not _is_done(run, (model.name, case.id, trial)) for trial in range(1, trials + 1)
            )
            answer_calls += open_trials
            answer_cost += open_trials * estimate

    if judge and suite.judge:
        spec = suite.judge
        # Answers do not exist yet, so assume both are as long as they can be.
        filler = "x" * (4 * suite.max_output_tokens)
        for case in suite.cases:
            size = len(encode(_judge_body(suite, spec, case, filler, filler)))
            args = (spec.model.provider, spec.model.id, size, spec.max_output_tokens)
            dearest = max(dearest, prices.upper_bound(*args))
            open_trials = sum(
                run is None or _judgement_is_open(run, (candidate.name, case.id, trial))
                for candidate in suite.candidates
                for trial in range(1, trials + 1)
            )
            judge_calls += open_trials
            judge_cost += open_trials * prices.estimate(*args)
    return Plan(answer_calls, answer_cost, judge_calls, judge_cost, dearest)


class Runner:
    def __init__(
        self,
        suite: Suite,
        trials: int,
        prices: PriceBook,
        client: GatewayClient,
        store: RunStore,
        limit: CostLimit,
        *,
        concurrency: int = 4,
        on_progress: Callable[[int, int, Decimal], None] = lambda done, total, spent: None,
    ) -> None:
        self._suite = suite
        self._trials = trials
        self._prices = prices
        self._client = client
        self._store = store
        self._limit = limit
        self._concurrency = concurrency
        self._on_progress = on_progress
        self._stop: StopRun | None = None

    async def run(self, *, judge: bool) -> StopRun | None:
        """Returns why the run ended early, or None if every planned call was made."""
        done = self._store.read()
        # Keeping the models of one case together means a run that stops early still has pairs.
        await self._work(
            partial(self._answer, model, case, trial)
            for trial in range(1, self._trials + 1)
            for case in self._suite.cases
            for model in self._suite.models
            if not _is_done(done, (model.name, case.id, trial))
        )
        if judge and self._suite.judge and self._stop is None:
            spec = self._suite.judge
            done = self._store.read()
            await self._work(
                partial(self._judge, spec, done, candidate, case, trial)
                for trial in range(1, self._trials + 1)
                for case in self._suite.cases
                for candidate in self._suite.candidates
                if _judgement_is_open(done, (candidate.name, case.id, trial))
            )
        if self._stop:
            self._store.stopped(self._stop.code, self._stop.message)
        return self._stop

    async def _work(self, jobs: Iterable[Job]) -> None:
        pending = list(jobs)
        total, finished = len(pending), 0
        queue = iter(pending)  # Shared by all workers, so each job is taken once.

        async def worker() -> None:
            nonlocal finished
            for job in queue:
                if self._stop:
                    return
                try:
                    await job()
                except StopRun as stop:
                    # Calls that are already running may finish: they are paid for.
                    self._stop = self._stop or stop
                    return
                finished += 1
                self._on_progress(finished, total, self._limit.spent)

        async with asyncio.TaskGroup() as group:
            for _ in range(min(self._concurrency, total)):
                group.create_task(worker())

    async def _answer(self, model: Model, case: Case, trial: int) -> None:
        body = build_body(model, self._suite.system, case.input, self._suite.max_output_tokens)
        answer, call = await self._call(model, encode(body), self._suite.max_output_tokens)
        grades: tuple[Grade, ...] = ()
        if answer and answer.outcome != "refusal":
            grades = tuple(grader.grade(answer.text) for grader in case.graders)
        self._store.answer(
            AnswerRecord(
                model=model.name,
                case=case.id,
                trial=trial,
                outcome=answer.outcome if answer else "error",
                text=answer.text if answer else "",
                grades=grades,
                call=call,
            )
        )

    async def _judge(
        self, spec: JudgeSpec, run: Run, candidate: Model, case: Case, trial: int
    ) -> None:
        baseline_answer = run.answers.get((self._suite.baseline, case.id, trial))
        candidate_answer = run.answers.get((candidate.name, case.id, trial))
        if not (baseline_answer and candidate_answer):
            return
        if not {baseline_answer.outcome, candidate_answer.outcome} <= {"ok", "truncated"}:
            return  # An error or a refusal is already reported. There is nothing to compare.

        first = shown_first(self._suite, candidate.name, case, trial)
        texts = [baseline_answer.text, candidate_answer.text]
        if texts[0].strip() == texts[1].strip():
            self._store.judgement(
                JudgementRecord(
                    candidate.name, case.id, trial, "identical", first, "tie", "same answer", None
                )
            )
            return

        if first == "candidate":
            texts.reverse()
        body = _judge_body(self._suite, spec, case, *texts)
        answer, call = await self._call(spec.model, encode(body), spec.max_output_tokens)
        verdict = read_verdict(answer.text, first) if answer and answer.outcome == "ok" else None
        self._store.judgement(
            JudgementRecord(
                candidate=candidate.name,
                case=case.id,
                trial=trial,
                outcome="ok" if verdict else "unusable" if answer else "error",
                first_shown=first,
                winner=verdict[0] if verdict else None,
                reason=verdict[1] if verdict else (answer.text if answer else ""),
                call=call,
            )
        )

    async def _call(
        self, model: Model, content: bytes, max_output_tokens: int
    ) -> tuple[Answer | None, CallResult]:
        """One paid call: reserve, record the intent, send, work out the cost, settle."""
        bound = self._prices.upper_bound(model.provider, model.id, len(content), max_output_tokens)
        await self._limit.reserve(bound)
        call_id = uuid.uuid4().hex
        charged = bound  # Until the real cost is known, assume the worst.
        try:
            self._store.started(call_id, bound)
            try:
                reply = await self._client.send(model.provider, content)
                answer = parse_answer(model.provider, reply.body)
            except CallFailed as failure:
                charged = bound if failure.maybe_billed else Decimal(0)
                return None, CallResult(
                    call_id,
                    charged,
                    cost=None if failure.maybe_billed else Decimal(0),
                    error=f"{failure.kind}: {failure.message}",
                )
            except BadResponse as bad:
                return None, CallResult(call_id, charged, error=f"bad_response: {bad}")
            except StopRun:
                charged = Decimal(0)
                self._store.released(call_id)
                raise

            cost = self._cost(model, answer)
            charged = bound if cost is None else cost
            return answer, CallResult(
                call_id,
                charged,
                cost=cost,
                latency_ms=reply.latency_ms,
                served_model=answer.served_model,
                request_id=reply.request_id,
                usage=asdict(answer.usage) if answer.usage else None,
                is_mock=answer.is_mock,
            )
        finally:
            await self._limit.settle(bound, charged)

    def _cost(self, model: Model, answer: Answer) -> Decimal | None:
        """Priced by the model that answered, as the gateway does. None if that is impossible."""
        if answer.usage is None:
            return None
        try:
            return self._prices.cost(
                model.provider,
                answer.served_model,
                answer.usage,
                tier=answer.tier,
                us_inference=answer.us_inference,
            )
        except UnknownPrice:
            return None


def _judge_body(
    suite: Suite, spec: JudgeSpec, case: Case, first: str, second: str
) -> dict[str, object]:
    prompt = build_prompt(suite, spec, case, first, second)
    return build_body(spec.model, JUDGE_SYSTEM, prompt, spec.max_output_tokens)


def _is_done(run: Run | None, key: tuple[str, str, int]) -> bool:
    """Errors are tried again on resume. Refusals are answers, and they were paid for."""
    answer = run.answers.get(key) if run else None
    return answer is not None and answer.outcome != "error"


def _judgement_is_open(run: Run, key: tuple[str, str, int]) -> bool:
    judgement = run.judgements.get(key)
    return judgement is None or judgement.outcome == "error"
