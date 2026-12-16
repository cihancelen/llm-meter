"""Prices, read from the gateway's own price file so there is only one place to update them.

This repeats the arithmetic of the gateway's PriceBook.cs, because the gateway does not return the
cost of a call to the client. Money is always Decimal.
"""

import json
import re
from dataclasses import dataclass
from decimal import Decimal
from pathlib import Path
from typing import Any

from llm_evals.errors import EvalError

PER_MILLION = Decimal(1_000_000)
SNAPSHOT_DATE = re.compile(r"-(\d{4}-\d{2}-\d{2}|\d{8})$")

# A provider adds a few tokens of its own around a prompt. This is far more than it needs.
PROMPT_OVERHEAD_TOKENS = 1_000

# Rough sizes, the same ones the gateway uses for its budget reservations.
BYTES_PER_TOKEN = {"openai": Decimal(4), "anthropic": Decimal("2.5")}


class UnknownPrice(EvalError):
    """There is no price for this model, tier or prompt length. Never treated as free."""


@dataclass(frozen=True)
class Usage:
    """Token counts. The four input kinds never overlap. Reasoning is a part of output."""

    input: int = 0
    cached_input: int = 0
    cache_write_short: int = 0
    cache_write_long: int = 0
    output: int = 0
    reasoning: int = 0

    @property
    def prompt_length(self) -> int:
        return self.input + self.cached_input + self.cache_write_short + self.cache_write_long


class PriceBook:
    def __init__(self, data: dict[str, Any]) -> None:
        self.version: str = data["version"]
        self._models: dict[tuple[str, str], dict[str, Any]] = {
            (provider["provider"], model["id"]): model
            for provider in data["providers"]
            for model in provider["models"]
        }

    @classmethod
    def load(cls, path: Path) -> "PriceBook":
        try:
            # parse_float keeps 0.1 exactly 0.1 instead of the nearest binary fraction.
            return cls(json.loads(path.read_text("utf-8"), parse_float=Decimal))
        except FileNotFoundError:
            raise EvalError(
                f"Price file not found: {path}\nRun from a clone of LLM Meter or pass --pricing."
            ) from None

    def cost(
        self,
        provider: str,
        model: str,
        usage: Usage,
        *,
        tier: str = "standard",
        us_inference: bool = False,
    ) -> Decimal:
        prices = self._find(provider, model)
        rates = self._rates(prices, tier, usage.prompt_length)
        base = rates["input"]
        total = (
            usage.input * base
            + usage.cached_input * rates.get("cachedInput", base)
            + usage.cache_write_short * rates.get("cacheWriteShort", base)
            + usage.cache_write_long * rates.get("cacheWriteLong", base)
            + usage.output * rates["output"]
        )
        multiplier = prices.get("usInferenceMultiplier", 1) if us_inference else 1
        return Decimal(total * multiplier / PER_MILLION)

    def estimate(self, provider: str, model: str, body_bytes: int, max_output: int) -> Decimal:
        """A typical input size, with an answer that uses its whole output limit."""
        tokens = int(body_bytes / BYTES_PER_TOKEN[provider]) + 1
        return self.cost(provider, model, Usage(input=tokens, output=max_output))

    def upper_bound(self, provider: str, model: str, body_bytes: int, max_output: int) -> Decimal:
        """The most one call can cost, used to keep a run below --max-cost.

        A text token covers at least one byte, so the size of the request body is a safe limit for
        the input. The dearest input rate covers automatic cache writes.
        """
        prices = self._find(provider, model)
        tokens = body_bytes + PROMPT_OVERHEAD_TOKENS
        rates = [self._rates(prices, "standard", 0), self._rates(prices, "standard", tokens)]
        input_rate = max(value for r in rates for key, value in r.items() if key != "output")
        output_rate = max(r["output"] for r in rates)
        multiplier = prices.get("usInferenceMultiplier", 1)
        total = (tokens * input_rate + max_output * output_rate) * multiplier
        return Decimal(total / PER_MILLION)

    def _find(self, provider: str, model: str) -> dict[str, Any]:
        # Asked for an alias, providers may answer with a dated name such as "gpt-4.1-2025-04-14".
        for name in (model, SNAPSHOT_DATE.sub("", model)):
            if found := self._models.get((provider, name)):
                return found
        raise UnknownPrice(
            f"No price for {provider} model '{model}' in price file {self.version}. "
            "Add it to src/LlmMeter.Gateway/Pricing/pricing.json first; "
            "without a price the cost limit cannot work."
        )

    @staticmethod
    def _rates(prices: dict[str, Any], tier: str, prompt_length: int) -> dict[str, Any]:
        entry = prices["tiers"].get(tier)
        if entry is None:
            raise UnknownPrice(f"No '{tier}' tier price for model '{prices['id']}'.")
        long_context = entry.get("longContext")
        if long_context and prompt_length > long_context["aboveInputTokens"]:
            entry = long_context
        rates: dict[str, Any] | None = entry["rates"]
        if rates is None:
            raise UnknownPrice(f"No long-context price for model '{prices['id']}'.")
        return rates
