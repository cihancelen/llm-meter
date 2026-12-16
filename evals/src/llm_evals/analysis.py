"""Turns recorded answers into the numbers shown in the terminal and in the HTML report."""

from collections import defaultdict
from collections.abc import Iterable, Mapping, Sequence
from dataclasses import dataclass
from decimal import Decimal

from llm_evals.stats import (
    Interval,
    Verdict,
    adjusted_confidence,
    decide,
    mean,
    mean_interval,
    quantile,
    savings_interval,
)
from llm_evals.store import AnswerRecord, JudgementRecord, Run
from llm_evals.suite import Model

# More missing pairs than this and the cases that failed could change the verdict.
MAX_MISSING_SHARE = 0.05
# Two models that fail everything look equally good. A baseline this weak points at the cases or the
# graders, and a drop could not show.
LOWEST_BASELINE_RATE = 0.5
# With fewer judged cases, or a judge this fond of one position, its opinion is not worth reading.
MAX_UNUSABLE_SHARE = 0.05

Answers = Mapping[tuple[str, int], AnswerRecord]
"""One model's answers by (case, trial)."""


@dataclass(frozen=True)
class ModelSummary:
    model: Model
    planned: int
    answered: int
    """Answers that were graded, including refusals, which count as failed."""
    refusals: int
    truncated: int
    errors: int
    not_run: int
    pass_rate: float | None
    pass_interval: Interval | None
    grader_rates: dict[str, float]
    total_cost: Decimal
    unknown_costs: int
    """Calls whose cost is not known. They are missing from total_cost."""
    cost_per_thousand: Decimal | None
    latency_median: float | None
    latency_p95: float | None
    served_models: tuple[str, ...]


@dataclass(frozen=True)
class Comparison:
    baseline: str
    candidate: str
    planned_pairs: int
    pairs: int
    """(case, trial) pairs that both models answered."""
    cases: int
    baseline_rate: float | None
    candidate_rate: float | None
    difference: Interval | None
    confidence: float
    margin: float
    verdict: Verdict
    reason: str
    saving: float | None
    saving_interval: Interval | None

    @property
    def drop(self) -> float | None:
        if self.baseline_rate is None or self.candidate_rate is None:
            return None
        return self.candidate_rate - self.baseline_rate


@dataclass(frozen=True)
class JudgeSummary:
    candidate: str
    baseline_wins: int
    candidate_wins: int
    ties: int
    unusable: int
    errors: int
    cases: int
    preference: float | None
    """-1: the judge always prefers the baseline. 1: always the candidate."""
    preference_interval: Interval | None
    first_shown_wins: int
    decided: int
    warnings: tuple[str, ...]


@dataclass(frozen=True)
class Analysis:
    models: tuple[ModelSummary, ...]
    comparisons: tuple[Comparison, ...]
    judge: tuple[JudgeSummary, ...]
    judge_cost: Decimal
    judge_unknown_costs: int
    charged: Decimal
    """What the run counted against --max-cost, retries and unknown costs included."""


def analyse(run: Run) -> Analysis:
    suite = run.suite
    answers = answers_by_model(run)
    planned = len(suite.cases) * run.trials
    confidence = adjusted_confidence(len(suite.candidates))
    judge_calls = [j.call for j in run.judgements.values() if j.call]
    return Analysis(
        models=tuple(summarise(m, answers[m.name], planned, seed=suite.seed) for m in suite.models),
        comparisons=tuple(
            compare(
                suite.baseline,
                answers[suite.baseline],
                candidate.name,
                answers[candidate.name],
                planned_pairs=planned,
                margin=suite.margin,
                min_cases=suite.min_cases,
                confidence=confidence,
                seed=suite.seed,
            )
            for candidate in suite.candidates
        ),
        judge=tuple(_summarise_judge(run, c, confidence) for c in suite.candidates)
        if run.judgements
        else (),
        judge_cost=sum((c.cost for c in judge_calls if c.cost is not None), Decimal(0)),
        judge_unknown_costs=sum(c.cost is None for c in judge_calls),
        charged=run.charged,
    )


def answers_by_model(run: Run) -> dict[str, dict[tuple[str, int], AnswerRecord]]:
    grouped: dict[str, dict[tuple[str, int], AnswerRecord]] = {m.name: {} for m in run.suite.models}
    for answer in run.answers.values():
        grouped[answer.model][answer.case, answer.trial] = answer
    return grouped


def summarise(model: Model, answers: Answers, planned: int, *, seed: int) -> ModelSummary:
    graded = [a for a in answers.values() if a.outcome != "error"]
    costs = [a.call.cost for a in graded if a.call.cost is not None]
    latencies = [a.call.latency_ms for a in graded if a.call.latency_ms is not None]
    per_case = _mean_by_case((a.case, float(a.passed)) for a in graded)

    by_grader: dict[str, list[float]] = defaultdict(list)
    for answer in graded:
        for grade in answer.grades:
            by_grader[grade.grader].append(float(grade.passed))

    return ModelSummary(
        model=model,
        planned=planned,
        answered=len(graded),
        refusals=sum(a.outcome == "refusal" for a in graded),
        truncated=sum(a.outcome == "truncated" for a in graded),
        errors=len(answers) - len(graded),
        not_run=planned - len(answers),
        pass_rate=mean(per_case) if per_case else None,
        pass_interval=mean_interval(per_case, 0, 1, confidence=0.95, seed=seed)
        if per_case
        else None,
        grader_rates={name: mean(values) for name, values in by_grader.items()},
        total_cost=sum(costs, Decimal(0)),
        unknown_costs=sum(a.call.cost is None for a in answers.values()),
        cost_per_thousand=sum(costs, Decimal(0)) / len(costs) * 1000 if costs else None,
        latency_median=quantile(latencies, 0.5) if latencies else None,
        latency_p95=quantile(latencies, 0.95) if latencies else None,
        served_models=tuple(
            sorted({a.call.served_model for a in graded if a.call.served_model} - {model.id})
        ),
    )


def compare(
    baseline: str,
    baseline_answers: Answers,
    candidate: str,
    candidate_answers: Answers,
    *,
    planned_pairs: int,
    margin: float,
    min_cases: int,
    confidence: float,
    seed: int,
) -> Comparison:
    """Compare two models on exactly the (case, trial) pairs that both answered."""
    pairs = [
        (baseline_answers[key], candidate_answers[key])
        for key in sorted(baseline_answers.keys() & candidate_answers.keys())
        if baseline_answers[key].outcome != "error" and candidate_answers[key].outcome != "error"
    ]
    before = _mean_by_case((b.case, float(b.passed)) for b, _ in pairs)
    after = _mean_by_case((c.case, float(c.passed)) for _, c in pairs)
    differences = [c - b for b, c in zip(before, after, strict=True)]

    difference = None
    if differences:
        difference = mean_interval(differences, -1, 1, confidence=confidence, seed=seed)
    verdict, reason = _verdict(difference, before, len(pairs), planned_pairs, margin, min_cases)
    saving, saving_interval = _savings(pairs, confidence, seed)
    return Comparison(
        baseline=baseline,
        candidate=candidate,
        planned_pairs=planned_pairs,
        pairs=len(pairs),
        cases=len(differences),
        baseline_rate=mean(before) if before else None,
        candidate_rate=mean(after) if after else None,
        difference=difference,
        confidence=confidence,
        margin=margin,
        verdict=verdict,
        reason=reason,
        saving=saving,
        saving_interval=saving_interval,
    )


def _verdict(
    difference: Interval | None,
    baseline_by_case: Sequence[float],
    pairs: int,
    planned_pairs: int,
    margin: float,
    min_cases: int,
) -> tuple[Verdict, str]:
    if difference is None:
        return Verdict.NOT_ENOUGH_EVIDENCE, "No case was answered by both models."
    cases = len(baseline_by_case)
    if cases < min_cases:
        return (
            Verdict.NOT_ENOUGH_EVIDENCE,
            f"Only {cases} cases were answered by both models. The suite asks for {min_cases}.",
        )
    missing = planned_pairs - pairs
    if missing > planned_pairs * MAX_MISSING_SHARE:
        return (
            Verdict.NOT_ENOUGH_EVIDENCE,
            f"{missing} of {planned_pairs} planned pairs are missing because calls failed or never "
            "ran. The missing ones could change the result.",
        )
    if (rate := mean(baseline_by_case)) < LOWEST_BASELINE_RATE:
        return (
            Verdict.NOT_ENOUGH_EVIDENCE,
            f"The baseline itself passed only {rate:.0%}, so a drop could hardly show. Check the "
            "cases, the graders and the output limit first.",
        )
    verdict = decide(difference, margin)
    low, high = f"{difference.low * 100:+.1f}", f"{difference.high * 100:+.1f}"
    reason = {
        Verdict.HOLDS: f"Even the low end of the interval ({low} points) is within the accepted "
        f"drop of {margin * 100:g} points.",
        Verdict.DROPS: f"The whole interval ({low} to {high} points) is below zero, and it reaches "
        f"past the accepted drop of {margin * 100:g} points.",
        Verdict.NOT_ENOUGH_EVIDENCE: f"The interval ({low} to {high} points) fits both no "
        f"drop and one above {margin * 100:g} points. More cases would narrow it.",
    }[verdict]
    return verdict, reason


def _savings(
    pairs: Sequence[tuple[AnswerRecord, AnswerRecord]], confidence: float, seed: int
) -> tuple[float | None, Interval | None]:
    """Share of the cost saved, from pairs where both costs are known."""
    by_case: dict[str, tuple[Decimal, Decimal]] = {}
    for before, after in pairs:
        if before.call.cost is not None and after.call.cost is not None:
            b, c = by_case.get(before.case, (Decimal(0), Decimal(0)))
            by_case[before.case] = (b + before.call.cost, c + after.call.cost)
    baseline_total = sum((b for b, _ in by_case.values()), Decimal(0))
    if not by_case or any(b == 0 for b, _ in by_case.values()):
        return None, None
    candidate_total = sum((c for _, c in by_case.values()), Decimal(0))
    # Totals stay Decimal. Only the resampling, which is an estimate anyway, uses floats.
    floats = [(float(b), float(c)) for b, c in by_case.values()]
    interval = savings_interval(floats, confidence=confidence, seed=seed)
    return float(1 - candidate_total / baseline_total), interval


def _summarise_judge(run: Run, candidate: Model, confidence: float) -> JudgeSummary:
    records = [j for j in run.judgements.values() if j.candidate == candidate.name]
    judged = [j for j in records if j.winner is not None]
    score = {"baseline": -1.0, "tie": 0.0, "candidate": 1.0}
    per_case = _mean_by_case((j.case, score[j.winner]) for j in judged if j.winner)
    decided = [j for j in judged if j.winner != "tie"]
    first_wins = sum(j.winner == j.first_shown for j in decided)
    unusable = sum(j.outcome == "unusable" for j in records)
    return JudgeSummary(
        candidate=candidate.name,
        baseline_wins=sum(j.winner == "baseline" for j in judged),
        candidate_wins=sum(j.winner == "candidate" for j in judged),
        ties=sum(j.winner == "tie" for j in judged),
        unusable=unusable,
        errors=sum(j.outcome == "error" for j in records),
        cases=len(per_case),
        preference=mean(per_case) if per_case else None,
        preference_interval=mean_interval(
            per_case, -1, 1, confidence=confidence, seed=run.suite.seed
        )
        if per_case
        else None,
        first_shown_wins=first_wins,
        decided=len(decided),
        warnings=tuple(
            _judge_warnings(run, candidate, records, len(per_case), unusable, first_wins, decided)
        ),
    )


def _judge_warnings(
    run: Run,
    candidate: Model,
    records: Sequence[JudgementRecord],
    cases: int,
    unusable: int,
    first_wins: int,
    decided: Sequence[JudgementRecord],
) -> Iterable[str]:
    suite = run.suite
    assert suite.judge is not None
    judge = suite.judge.model
    baseline = next(m for m in suite.models if m.name == suite.baseline)
    related = [m.name for m in (baseline, candidate) if m.provider == judge.provider]
    if len(related) == 1:
        yield (
            f"The judge {judge.id} comes from the same provider as {related[0]} only, and judges "
            "tend to favour their own family."
        )
    if cases < suite.min_cases:
        yield f"Only {cases} cases were judged. The suite asks for {suite.min_cases}."
    if unusable > len(records) * MAX_UNUSABLE_SHARE:
        yield f"{unusable} of {len(records)} judgements could not be read."
    if decided:
        # A fair judge picks the first answer about half of the time. Two standard errors away
        # from that is unlikely to be chance.
        share = first_wins / len(decided)
        if len(decided) >= 10 and abs(share - 0.5) > 1 / len(decided) ** 0.5:
            yield f"The judge picked the answer shown first in {share:.0%} of its decisions."


def _mean_by_case(values: Iterable[tuple[str, float]]) -> list[float]:
    grouped: dict[str, list[float]] = defaultdict(list)
    for case, value in values:
        grouped[case].append(value)
    return [mean(grouped[case]) for case in sorted(grouped)]
