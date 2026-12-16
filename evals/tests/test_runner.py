"""Whole runs against a scripted gateway."""

import asyncio
import json
from decimal import Decimal

import httpx
import pytest

from llm_evals.analysis import analyse
from llm_evals.cost_limit import CostLimit
from llm_evals.errors import EvalError, StopRun
from llm_evals.pricing import PriceBook
from llm_evals.runner import make_plan
from llm_evals.stats import Verdict
from tests.conftest import Bench, gateway_error, make_suite, reply


@pytest.mark.anyio
async def test_a_complete_run(bench: Bench) -> None:
    run = await bench.run(make_suite(3), reply)
    assert len(run.answers) == len(bench.requests) == 3 * 2 * 2
    assert run.stopped is None
    assert all(a.passed for a in run.answers.values())
    assert run.charged == sum(a.call.cost or 0 for a in run.answers.values()) == bench.limit.spent
    assert run.charged > 0


@pytest.mark.anyio
async def test_requests_carry_the_gateway_headers(bench: Bench) -> None:
    await bench.run(make_suite(1, feature="evals"), reply)
    by_path = {r.url.path: r.headers for r in bench.requests}
    assert by_path["/anthropic/v1/messages"]["x-api-key"] == "key"
    assert by_path["/anthropic/v1/messages"]["anthropic-version"] == "2026-10-21"
    assert by_path["/openai/v1/responses"]["authorization"] == "Bearer key"
    for headers in by_path.values():
        assert headers["x-meter-feature"] == "evals"
        assert headers["x-meter-user"] == "llm-evals"


# --- The cost limit -----------------------------------------------------------------------------


@pytest.mark.anyio
async def test_parallel_calls_never_pass_the_limit(bench: Bench) -> None:
    """Every answer costs as much as it possibly can, the worst case for the limit."""

    def dearest(request: httpx.Request) -> httpx.Response:
        usage = {"input_tokens": len(request.content) + 900, "output_tokens": 100}
        return reply(request, usage=usage)

    run = await bench.run(make_suite(50), dearest, max_cost="0.05", concurrency=16)
    assert run.stopped
    assert 0 < len(run.answers) < 200
    assert Decimal("0.04") < run.charged <= Decimal("0.05")


@pytest.mark.anyio
async def test_a_call_that_could_pass_the_limit_is_not_sent(bench: Bench) -> None:
    run = await bench.run(make_suite(), reply, max_cost="0.0001")
    assert bench.requests == []
    assert run.stopped and "--max-cost" in run.stopped


@pytest.mark.anyio
async def test_a_waiting_call_starts_when_a_reservation_turns_out_cheaper() -> None:
    limit = CostLimit(Decimal(10))
    await limit.reserve(Decimal(8))
    waiting = asyncio.create_task(limit.reserve(Decimal(5)))
    await asyncio.sleep(0)
    assert not waiting.done()
    await limit.settle(Decimal(8), Decimal(1))
    await waiting
    assert (limit.spent, limit.reserved) == (Decimal(1), Decimal(5))


@pytest.mark.anyio
async def test_waiting_calls_give_up_once_nothing_can_free_money() -> None:
    limit = CostLimit(Decimal(10))
    await limit.reserve(Decimal(8))
    waiting = asyncio.create_task(limit.reserve(Decimal(5)))
    await asyncio.sleep(0)
    await limit.settle(Decimal(8), Decimal(8))
    with pytest.raises(StopRun, match="max-cost"):
        await waiting


@pytest.mark.anyio
async def test_an_answer_without_usage_is_charged_at_the_upper_bound(bench: Bench) -> None:
    run = await bench.run(make_suite(1), lambda r: reply(r, usage=None))
    assert all(a.call.cost is None for a in run.answers.values())
    assert run.charged > 0
    summary = analyse(run).models[0]
    assert summary.unknown_costs == 2
    assert summary.cost_per_thousand is None


@pytest.mark.anyio
async def test_an_answer_from_an_unpriced_model_has_an_unknown_cost(bench: Bench) -> None:
    run = await bench.run(make_suite(1), lambda r: reply(r, model="surprise-model"))
    assert {a.call.cost for a in run.answers.values()} == {None}
    assert run.charged > 0


def test_a_model_without_a_price_blocks_the_run(prices: PriceBook) -> None:
    models = [
        {"id": "claude-sonnet-5-5", "provider": "anthropic"},
        {"id": "brand-new", "provider": "openai"},
    ]
    with pytest.raises(EvalError, match="No price for openai model 'brand-new'"):
        make_plan(make_suite(models=models), prices, 1, judge=False, run=None)


# --- Budgets, rate limits and failures ------------------------------------------------------------


@pytest.mark.anyio
async def test_a_used_up_budget_stops_the_run_and_keeps_the_results(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        if len(bench.requests) > 5:
            return gateway_error(429, "budget_exceeded", retry=False, retry_after=40000)
        return reply(request)

    run = await bench.run(make_suite(20), handler, concurrency=1)
    assert len(bench.requests) == 6
    assert len(run.answers) == 5
    assert run.stopped and "budget_exceeded" in run.stopped
    assert bench.waits == []
    # The refused call never reached a model, so it costs nothing.
    assert run.charged == sum(a.call.cost or 0 for a in run.answers.values())
    assert analyse(run).comparisons[0].verdict is Verdict.NOT_ENOUGH_EVIDENCE


@pytest.mark.parametrize("code", ["rate_limited", "budget_reserved"])
@pytest.mark.anyio
async def test_a_passing_429_waits_as_long_as_it_is_told(bench: Bench, code: str) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        if len(bench.requests) == 1:
            return gateway_error(429, code, retry=True, retry_after=17)
        return reply(request)

    run = await bench.run(make_suite(1), handler, concurrency=1)
    assert bench.waits == [17]
    assert len(run.answers) == 4
    assert all(a.outcome == "ok" for a in run.answers.values())


@pytest.mark.anyio
async def test_a_rate_limit_that_stays_fails_the_call_without_cost(bench: Bench) -> None:
    run = await bench.run(make_suite(1), lambda _: httpx.Response(429), concurrency=1)
    assert {a.outcome for a in run.answers.values()} == {"error"}
    assert run.charged == 0
    assert len(bench.waits) == 4 * 5
    assert bench.waits[4] > bench.waits[0]


@pytest.mark.anyio
async def test_a_lost_answer_is_not_sent_again_and_counts_as_spent(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        raise httpx.ReadTimeout("no answer", request=request)

    run = await bench.run(make_suite(1), handler)
    assert len(bench.requests) == 4
    assert all(a.call.cost is None and a.call.charged > 0 for a in run.answers.values())


@pytest.mark.anyio
async def test_a_gateway_timeout_counts_as_spent_too(bench: Bench) -> None:
    run = await bench.run(
        make_suite(1), lambda _: gateway_error(504, "provider_timeout", retry=False)
    )
    assert len(bench.requests) == 4
    assert run.charged > 0


@pytest.mark.anyio
async def test_an_unreachable_gateway_stops_the_run(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError("refused", request=request)

    run = await bench.run(make_suite(5), handler, concurrency=1)
    assert run.stopped and "No connection" in run.stopped
    assert run.charged == 0


@pytest.mark.anyio
async def test_a_wrong_key_stops_after_one_call(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        return gateway_error(401, "invalid_gateway_key", retry=False)

    run = await bench.run(make_suite(5), handler, concurrency=1)
    assert len(bench.requests) == 1
    assert run.stopped


@pytest.mark.anyio
async def test_one_failing_case_does_not_hide(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        if b"say 3" in request.content and b"luna" in request.content:
            return httpx.Response(400, json={"error": {"message": "bad", "code": "invalid"}})
        return reply(request)

    run = await bench.run(make_suite(30), handler)
    analysis = analyse(run)
    luna = analysis.models[1]
    assert (luna.errors, luna.answered, luna.pass_rate) == (2, 58, 1.0)
    assert analysis.comparisons[0].pairs == 58
    assert analysis.comparisons[0].planned_pairs == 60


@pytest.mark.anyio
async def test_many_failures_prevent_a_verdict(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        if b"say 1" in request.content and b"luna" in request.content:
            return httpx.Response(400)
        return reply(request, "yes" if b"claude" in request.content else "no")

    run = await bench.run(make_suite(40), handler)
    comparison = analyse(run).comparisons[0]
    assert comparison.verdict is Verdict.NOT_ENOUGH_EVIDENCE
    assert "missing" in comparison.reason


@pytest.mark.anyio
@pytest.mark.parametrize(
    ("text", "verdict"), [("yes", Verdict.HOLDS), ("no", Verdict.NOT_ENOUGH_EVIDENCE)]
)
async def test_two_models_that_fail_everything_are_not_called_equal(
    bench: Bench, text: str, verdict: Verdict
) -> None:
    run = await bench.run(make_suite(80), lambda r: reply(r, text))
    assert analyse(run).comparisons[0].verdict is verdict


@pytest.mark.anyio
async def test_refusals_count_as_failed_answers_and_are_listed(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        refuses = b"claude" in request.content and b"say 0" in request.content
        return reply(request, "yes", **({"stop_reason": "refusal"} if refuses else {}))

    summary = analyse(await bench.run(make_suite(4), handler)).models[0]
    assert (summary.refusals, summary.answered, summary.pass_rate) == (2, 8, 0.75)


# --- Resume ---------------------------------------------------------------------------------------


@pytest.mark.anyio
async def test_resume_sends_only_what_is_missing(bench: Bench) -> None:
    def broken_later(request: httpx.Request) -> httpx.Response:
        if len(bench.requests) > 7:
            return gateway_error(429, "budget_exceeded", retry=False)
        return reply(request)

    suite = make_suite(5)
    first = await bench.run(suite, broken_later, concurrency=1)
    assert len(first.answers) == 7

    bench.requests.clear()
    second = await bench.run(suite, reply)
    assert len(bench.requests) == 20 - 7
    assert len(second.answers) == 20
    assert second.stopped is None

    bench.requests.clear()
    third = await bench.run(suite, reply)
    assert bench.requests == []
    assert third.charged == second.charged


@pytest.mark.anyio
async def test_resume_tries_failed_calls_again(bench: Bench) -> None:
    suite = make_suite(2)
    await bench.run(suite, lambda _: httpx.Response(400))
    run = await bench.run(suite, reply)
    assert {a.outcome for a in run.answers.values()} == {"ok"}


@pytest.mark.anyio
async def test_the_limit_includes_what_earlier_attempts_spent(bench: Bench) -> None:
    suite = make_suite(50)
    first = await bench.run(suite, reply, max_cost="0.02")
    assert first.stopped
    bench.requests.clear()
    second = await bench.run(suite, reply, max_cost="0.02")
    assert bench.requests == []
    assert second.charged == first.charged


@pytest.mark.anyio
async def test_a_crash_during_a_call_counts_that_call_at_its_upper_bound(bench: Bench) -> None:
    suite = make_suite(1)
    await bench.run(suite, reply, concurrency=1)
    lines = bench.store.file.read_text().splitlines()
    assert json.loads(lines[-1])["type"] == "answer"
    # The process died while it wrote the last line.
    bench.store.file.write_text("\n".join(lines[:-1]) + "\n" + lines[-1][:40])

    crashed = bench.store.read()
    assert len(crashed.answers) == 3
    known = sum(a.call.cost or 0 for a in crashed.answers.values())
    assert crashed.charged == known + Decimal(json.loads(lines[-2])["upper_bound"])

    bench.requests.clear()
    assert len((await bench.run(suite, reply)).answers) == 4
    assert len(bench.requests) == 1
