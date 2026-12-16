import json
from typing import Any

import httpx
import pytest

from llm_evals.analysis import analyse
from llm_evals.judge import read_verdict, shown_first
from llm_evals.suite import Suite
from tests.conftest import Bench, make_suite, reply

JUDGE = {"id": "claude-opus-5-5", "provider": "anthropic", "criteria": "Shorter is better."}


def judged_suite(cases: int = 30) -> Suite:
    return make_suite(cases, judge=JUDGE, trials=1)


def is_judge(request: httpx.Request) -> bool:
    return bool(json.loads(request.content)["model"] == JUDGE["id"])


def answer_like_the_model(request: httpx.Request) -> httpx.Response:
    return reply(request, "long answer" if b"claude" in request.content else "short")


def prompt_of(request: httpx.Request) -> dict[str, Any]:
    prompt: dict[str, Any] = json.loads(json.loads(request.content)["messages"][0]["content"])
    return prompt


@pytest.mark.anyio
async def test_the_judge_only_runs_when_asked(bench: Bench) -> None:
    run = await bench.run(judged_suite(), answer_like_the_model)
    assert not any(is_judge(r) for r in bench.requests)
    assert analyse(run).judge == ()


@pytest.mark.anyio
async def test_the_judge_is_blind_and_the_order_is_mixed(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        if not is_judge(request):
            return answer_like_the_model(request)
        winner = "A" if prompt_of(request)["answer_A"] == "short" else "B"
        return reply(request, json.dumps({"reason": "shorter", "winner": winner}))

    run = await bench.run(judged_suite(), handler, judge=True)
    prompts = [prompt_of(r) for r in bench.requests if is_judge(r)]
    text = json.dumps(prompts)
    assert "sonnet" not in text and "luna" not in text
    assert {p["answer_A"] for p in prompts} == {"short", "long answer"}

    # The winners are mapped back correctly, whatever the order was.
    analysis = analyse(run)
    assert analysis.judge[0].candidate_wins == 30
    assert analysis.judge[0].preference == 1


@pytest.mark.anyio
async def test_judge_cost_is_separate_from_the_models(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        if is_judge(request):
            return reply(request, '{"winner": "tie"}')
        return answer_like_the_model(request)

    run = await bench.run(judged_suite(), handler, judge=True)
    analysis = analyse(run)
    assert analysis.judge_cost > 0
    assert analysis.judge_cost + sum(m.total_cost for m in analysis.models) == run.charged


@pytest.mark.anyio
async def test_a_judge_that_always_picks_the_first_answer_is_called_out(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        if is_judge(request):
            return reply(request, '{"winner": "A"}')
        return answer_like_the_model(request)

    judge = analyse(await bench.run(judged_suite(), handler, judge=True)).judge[0]
    assert judge.first_shown_wins == judge.decided == 30
    assert any("shown first in 100%" in w for w in judge.warnings)
    assert any("same provider" in w for w in judge.warnings)


@pytest.mark.anyio
async def test_unreadable_judgements_are_reported_and_not_paid_twice(bench: Bench) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        return reply(request, "A!") if is_judge(request) else answer_like_the_model(request)

    suite = judged_suite()
    judge = analyse(await bench.run(suite, handler, judge=True)).judge[0]
    assert (judge.unusable, judge.preference) == (30, None)
    assert any("could not be read" in w for w in judge.warnings)
    bench.requests.clear()
    await bench.run(suite, handler, judge=True)
    assert bench.requests == []


@pytest.mark.anyio
async def test_identical_answers_are_a_tie_without_a_call(bench: Bench) -> None:
    run = await bench.run(judged_suite(), reply, judge=True)
    assert not any(is_judge(r) for r in bench.requests)
    assert analyse(run).judge[0].ties == 30


def test_the_order_is_stable_for_a_resume_and_balanced() -> None:
    suite = judged_suite(200)
    first = [shown_first(suite, "gpt-6-luna", c, 1) for c in suite.cases]
    assert first == [shown_first(suite, "gpt-6-luna", c, 1) for c in suite.cases]
    assert 70 < first.count("baseline") < 130


@pytest.mark.parametrize("text", ["", "A", "[]", '{"winner": "C"}', '{"winner": ["A"]}', "{}"])
def test_a_verdict_is_never_guessed(text: str) -> None:
    assert read_verdict(text, "baseline") is None
