"""Shared helpers: a small suite, real prices and a gateway that plays back scripted responses."""

import json
from collections.abc import Callable
from decimal import Decimal
from pathlib import Path
from typing import Any

import httpx
import pytest

from llm_evals.cost_limit import CostLimit
from llm_evals.demo import anthropic_body, openai_body
from llm_evals.gateway import GatewayClient
from llm_evals.pricing import PriceBook
from llm_evals.runner import Runner
from llm_evals.store import Run, RunStore
from llm_evals.suite import Suite, parse_suite

PRICES = Path(__file__).parents[2] / "src/LlmMeter.Gateway/Pricing/pricing.json"

Handler = Callable[[httpx.Request], httpx.Response]


@pytest.fixture(scope="session")
def anyio_backend() -> str:
    """Async tests run with the pytest plugin of anyio, which comes with httpx."""
    return "asyncio"


@pytest.fixture(scope="session")
def prices() -> PriceBook:
    return PriceBook.load(PRICES)


def raw_suite(case_count: int = 3, **overrides: Any) -> dict[str, Any]:
    return {
        "name": "tiny",
        "baseline": "claude-sonnet-5-5",
        "trials": 2,
        "max_output_tokens": 100,
        "models": [
            {"id": "claude-sonnet-5-5", "provider": "anthropic"},
            {"id": "gpt-6-luna", "provider": "openai"},
        ],
        "graders": [{"type": "exact"}],
        "cases": [
            {"id": f"c{i}", "input": f"say {i}", "expected": "yes"} for i in range(case_count)
        ],
    } | overrides


def make_suite(cases: int = 3, **overrides: Any) -> Suite:
    return parse_suite(raw_suite(cases, **overrides))


def reply(request: httpx.Request, text: str = "yes", **extra: Any) -> httpx.Response:
    """A successful answer in the format the request asked for."""
    model = json.loads(request.content)["model"]
    build = openai_body if request.url.path.startswith("/openai") else anthropic_body
    return httpx.Response(200, json=build(model, text) | extra)


def gateway_error(
    status: int, code: str, *, retry: bool, retry_after: int | None = None
) -> httpx.Response:
    """An error made by LLM Meter itself, as in GatewayError.cs."""
    headers = {"X-Meter-Error": code, "x-should-retry": str(retry).lower()}
    if retry_after is not None:
        headers["Retry-After"] = str(retry_after)
    return httpx.Response(status, headers=headers, json={"error": {"message": code, "code": code}})


class Bench:
    """Runs a suite against a scripted gateway and keeps track of what was sent."""

    def __init__(self, directory: Path, prices: PriceBook) -> None:
        self.store = RunStore(directory)
        self.prices = prices
        self.requests: list[httpx.Request] = []
        self.waits: list[float] = []
        self.limit = CostLimit(Decimal(0))

    async def run(
        self,
        suite: Suite,
        handler: Handler,
        *,
        max_cost: str = "10",
        concurrency: int = 4,
        judge: bool = False,
    ) -> Run:
        spent = Decimal(0)
        if self.store.file.exists():
            spent = self.store.read().charged
        else:
            RunStore.create(self.store.directory, suite, suite.trials, self.prices.version)
        self.limit = CostLimit(Decimal(max_cost), spent)

        def record(request: httpx.Request) -> httpx.Response:
            self.requests.append(request)
            return handler(request)

        async def no_wait(seconds: float) -> None:
            self.waits.append(seconds)

        transport = httpx.MockTransport(record)
        async with GatewayClient(
            "http://gateway", "key", suite.feature, transport=transport, sleep=no_wait
        ) as client:
            runner = Runner(
                suite,
                suite.trials,
                self.prices,
                client,
                self.store,
                self.limit,
                concurrency=concurrency,
            )
            await runner.run(judge=judge)
        return self.store.read()


@pytest.fixture
def bench(tmp_path: Path, prices: PriceBook) -> Bench:
    return Bench(tmp_path / "run", prices)
