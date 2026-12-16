import random

from llm_evals.stats import (
    Interval,
    Verdict,
    adjusted_confidence,
    decide,
    mean_interval,
    quantile,
    savings_interval,
    smallest_provable_margin,
)


def difference(values: list[float]) -> Interval:
    return mean_interval(values, -1, 1, confidence=0.95, seed=1)


def test_identical_answers_on_a_few_cases_prove_nothing() -> None:
    # A plain bootstrap would give [0, 0] here and call it certain.
    assert decide(difference([0.0] * 10), 0.05) is Verdict.NOT_ENOUGH_EVIDENCE


def test_identical_answers_on_many_cases_hold() -> None:
    assert decide(difference([0.0] * 200), 0.05) is Verdict.HOLDS


def test_a_clear_drop_is_found() -> None:
    assert decide(difference([-1.0] * 15 + [0.0] * 15), 0.05) is Verdict.DROPS


def test_a_small_drop_within_the_margin_holds() -> None:
    assert decide(Interval(-0.03, -0.01), 0.05) is Verdict.HOLDS


def test_an_interval_on_both_sides_is_undecided() -> None:
    assert decide(Interval(-0.2, 0.1), 0.05) is Verdict.NOT_ENOUGH_EVIDENCE


def test_intervals_are_reproducible() -> None:
    values = [0.0, -1.0, 1.0, 0.0, -1.0] * 5
    assert difference(values) == difference(values)


def test_the_interval_covers_the_truth_about_as_often_as_it_claims() -> None:
    """30 cases, where the candidate is worse on 20% and better on 10% of all cases."""
    rng = random.Random(7)
    rounds = 100
    covered = 0
    for _ in range(rounds):
        values = rng.choices([-1.0, 0.0, 1.0], weights=[20, 70, 10], k=30)
        interval = difference(values)
        covered += interval.low <= -0.1 <= interval.high
    assert covered >= 90


def test_more_cases_prove_smaller_margins() -> None:
    few, many = (smallest_provable_margin(n, confidence=0.95, seed=1) for n in (20, 100))
    assert many < 0.05 < few


def test_savings_interval() -> None:
    same = savings_interval([(2.0, 1.0)] * 10, confidence=0.95, seed=1)
    assert same == Interval(0.5, 0.5)
    mixed = savings_interval([(1.0, 0.2), (10.0, 9.0)] * 10, confidence=0.95, seed=1)
    assert 0 < mixed.low < mixed.high < 0.8


def test_several_candidates_need_more_confidence() -> None:
    assert adjusted_confidence(1) == 0.95
    assert round(adjusted_confidence(5), 6) == 0.99


def test_quantile() -> None:
    assert quantile([4, 1, 3, 2], 0.5) == 2.5
    assert quantile([7], 0.95) == 7
