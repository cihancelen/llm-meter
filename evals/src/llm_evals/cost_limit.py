"""The hard spending limit of a run."""

import asyncio
from decimal import Decimal

from llm_evals.errors import StopRun


class CostLimit:
    """Admits a call only if even its highest possible cost still fits.

    The price of a call is known once it ends. Checking only what was already spent would let
    several parallel calls pass the limit together, so each one first reserves its upper bound.
    """

    def __init__(self, limit: Decimal, already_spent: Decimal = Decimal(0)) -> None:
        self.limit = limit
        self.spent = already_spent
        self.reserved = Decimal(0)
        self._changed = asyncio.Condition()

    async def reserve(self, upper_bound: Decimal) -> None:
        async with self._changed:
            while self.spent + self.reserved + upper_bound > self.limit:
                if self.reserved == 0:
                    raise StopRun(
                        "max_cost",
                        f"The next call could pass --max-cost: ${self.spent:.4f} of "
                        f"${self.limit} is used and it may cost up to ${upper_bound:.4f}.",
                    )
                # Running calls usually cost far less than they reserved, so this one may still fit.
                await self._changed.wait()
            self.reserved += upper_bound

    async def settle(self, upper_bound: Decimal, charge: Decimal) -> None:
        """Replace a reservation with what the call really cost."""
        async with self._changed:
            self.reserved -= upper_bound
            self.spent += charge
            self._changed.notify_all()
