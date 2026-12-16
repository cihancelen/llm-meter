"""Number formats and wording shared by the terminal and the HTML report."""

from decimal import Decimal

from llm_evals.stats import Interval, Verdict

MOCK_NOTICE = (
    "MOCK OUTPUT. These answers are canned, not written by a model. "
    "The numbers say nothing about the quality, cost or speed of any real model."
)

VERDICTS = {
    Verdict.HOLDS: "Quality holds",
    Verdict.DROPS: "Quality drops",
    Verdict.NOT_ENOUGH_EVIDENCE: "Not enough evidence",
}


def money(amount: Decimal | None) -> str:
    if amount is None:
        return "unknown"
    if 0 < amount < Decimal("0.0001"):
        return "<$0.0001"
    return f"${amount:,.2f}" if amount >= 100 else f"${amount:.4f}"


def percent(share: float | None) -> str:
    return "n/a" if share is None else f"{share * 100:.1f}%"


def percent_range(interval: Interval | None) -> str:
    if interval is None:
        return "n/a"
    return f"{interval.low * 100:.0f} to {interval.high * 100:.0f}%"


def points(difference: float | None) -> str:
    return "n/a" if difference is None else f"{difference * 100:+.1f} points"


def points_range(interval: Interval | None) -> str:
    if interval is None:
        return "n/a"
    return f"{interval.low * 100:+.1f} to {interval.high * 100:+.1f}"


def milliseconds(value: float | None) -> str:
    if value is None:
        return "n/a"
    return f"{value:.0f} ms" if value < 1000 else f"{value / 1000:.1f} s"


def saving(share: float | None, interval: Interval | None) -> str:
    if share is None or interval is None:
        return "Saving unknown, because costs are missing"
    if share >= 0:
        return f"Costs {share:.0%} less ({percent_range(interval)})"
    return f"Costs {-share:.0%} more ({-interval.high * 100:.0f} to {-interval.low * 100:.0f}%)"


def display_name(model: str, is_mock: bool) -> str:
    """Puts the label next to every number, so a cropped screenshot still carries it."""
    return f"{model} (mock)" if is_mock else model
