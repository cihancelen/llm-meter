"""Confidence intervals and the rule that turns one into a verdict.

Everything resamples whole cases. Repeated trials of one case resemble each other, so counting each
trial as separate evidence would make the intervals too narrow.
"""

import random
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from enum import StrEnum

RESAMPLES = 10_000


@dataclass(frozen=True)
class Interval:
    low: float
    high: float


class Verdict(StrEnum):
    HOLDS = "holds"
    """Any drop is smaller than the accepted margin."""
    DROPS = "drops"
    """Quality is lower, and it may be lower by more than the margin."""
    NOT_ENOUGH_EVIDENCE = "not_enough_evidence"
    """The data fits both a harmless and a harmful difference."""


def mean(values: Sequence[float]) -> float:
    return sum(values) / len(values)


def mean_interval(
    values: Sequence[float], lowest: float, highest: float, *, confidence: float, seed: int
) -> Interval:
    """Percentile bootstrap for a mean of per-case values that lie between lowest and highest.

    A plain bootstrap fails on small samples without any variation: ten cases without a difference
    would give an interval of exactly [0, 0], a certainty nobody has. Two imaginary cases, one at
    each extreme, prevent that. It is the idea behind the Agresti-Min interval for paired
    proportions, and it makes the result a little more cautious.
    """
    padded = [*values, lowest, highest]
    size = len(padded)
    return _bootstrap(lambda rng: sum(rng.choices(padded, k=size)) / size, confidence, seed)


def savings_interval(
    pairs: Sequence[tuple[float, float]], *, confidence: float, seed: int
) -> Interval:
    """Interval for the share saved, from (baseline cost, candidate cost) per case."""

    def saved(rng: random.Random) -> float:
        sample = rng.choices(pairs, k=len(pairs))
        return 1 - sum(c for _, c in sample) / sum(b for b, _ in sample)

    return _bootstrap(saved, confidence, seed)


def decide(difference: Interval, margin: float) -> Verdict:
    """Compare the interval of (candidate - baseline) with the largest drop we accept."""
    if difference.low >= -margin:
        return Verdict.HOLDS
    if difference.high < 0:
        return Verdict.DROPS
    return Verdict.NOT_ENOUGH_EVIDENCE


def smallest_provable_margin(cases: int, *, confidence: float, seed: int) -> float:
    """The best a suite of this size can do: its interval if both models never differ."""
    return -mean_interval([0.0] * cases, -1, 1, confidence=confidence, seed=seed).low


def adjusted_confidence(comparisons: int, confidence: float = 0.95) -> float:
    """Bonferroni: with several candidates, one of them looks good by luck more easily."""
    return 1 - (1 - confidence) / max(1, comparisons)


def quantile(values: Sequence[float], share: float) -> float:
    """Linear interpolation between the closest ranks."""
    ordered = sorted(values)
    position = share * (len(ordered) - 1)
    below = int(position)
    above = min(below + 1, len(ordered) - 1)
    return ordered[below] + (ordered[above] - ordered[below]) * (position - below)


def _bootstrap(
    statistic: Callable[[random.Random], float], confidence: float, seed: int
) -> Interval:
    rng = random.Random(seed)
    results = [statistic(rng) for _ in range(RESAMPLES)]
    tail = (1 - confidence) / 2
    return Interval(quantile(results, tail), quantile(results, 1 - tail))
