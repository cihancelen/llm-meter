from decimal import Decimal
from pathlib import Path

import pytest

from llm_evals.pricing import PriceBook, UnknownPrice, Usage

# Own numbers instead of the real file, so a price update does not break these tests.
BOOK = PriceBook(
    {
        "version": "test",
        "providers": [
            {
                "provider": "openai",
                "models": [
                    {
                        "id": "m",
                        "usInferenceMultiplier": Decimal("1.1"),
                        "tiers": {
                            "standard": {
                                "rates": {
                                    "input": Decimal("0.1"),
                                    "cachedInput": Decimal("0.01"),
                                    "cacheWriteShort": Decimal("0.2"),
                                    "output": 2,
                                },
                                "longContext": {
                                    "aboveInputTokens": 1000,
                                    "rates": {"input": 1, "output": 3},
                                },
                            },
                            "flex": {
                                "rates": {"input": 1, "output": 1},
                                "longContext": {"aboveInputTokens": 1000, "rates": None},
                            },
                        },
                    }
                ],
            }
        ],
    }
)


def test_each_kind_of_token_has_its_own_rate() -> None:
    usage = Usage(input=100, cached_input=200, cache_write_short=300, cache_write_long=50, output=7)
    # 100*0.1 + 200*0.01 + 300*0.2 + 50*0.1 (no long rate, so the input rate) + 7*2
    assert BOOK.cost("openai", "m", usage) == Decimal("91") / 1_000_000


def test_a_long_prompt_pays_the_long_rate_for_everything() -> None:
    assert BOOK.cost("openai", "m", Usage(input=1000)) == Decimal("0.0001")
    assert BOOK.cost("openai", "m", Usage(input=1001, output=1)) == Decimal("0.001004")


def test_dated_names_and_the_us_multiplier() -> None:
    usage = Usage(input=1000)
    assert BOOK.cost("openai", "m-2026-01-31", usage) == Decimal("0.0001")
    assert BOOK.cost("openai", "m-20260131", usage, us_inference=True) == Decimal("0.00011")


@pytest.mark.parametrize(
    ("provider", "model", "tier", "tokens"),
    [
        ("openai", "new-model", "standard", 1),
        ("anthropic", "m", "standard", 1),
        ("openai", "m", "ultrafast", 1),
        ("openai", "m", "flex", 1001),
        ("openai", "ft:m:custom", "standard", 1),
    ],
)
def test_an_unknown_price_is_an_error_and_never_zero(
    provider: str, model: str, tier: str, tokens: int
) -> None:
    with pytest.raises(UnknownPrice):
        BOOK.cost(provider, model, Usage(input=tokens), tier=tier)


def test_the_upper_bound_covers_the_dearest_way_to_bill_a_call() -> None:
    # 500 bytes can be at most 500 tokens, and with the overhead the long rates could apply.
    bound = BOOK.upper_bound("openai", "m", 500, 10)
    dearest = BOOK.cost("openai", "m", Usage(input=1500, output=10), us_inference=True)
    assert bound >= dearest


def test_the_real_price_file_loads() -> None:
    path = Path(__file__).parents[2] / "src/LlmMeter.Gateway/Pricing/pricing.json"
    cost = PriceBook.load(path).cost("anthropic", "claude-haiku-5-5", Usage(input=1, output=1))
    assert cost > 0
