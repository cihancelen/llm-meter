from typing import Any

import pytest

from llm_evals.demo import anthropic_body, openai_body
from llm_evals.pricing import Usage
from llm_evals.providers import BadResponse, build_body, parse_answer
from llm_evals.suite import Model

OPENAI = Model("m", "gpt-6-luna", "openai", {"reasoning": {"effort": "low"}})
ANTHROPIC = Model("m", "claude-haiku-5-5", "anthropic", {})


def test_openai_request() -> None:
    assert build_body(OPENAI, "Be brief.", "Hi", 50) == {
        "model": "gpt-6-luna",
        "instructions": "Be brief.",
        "input": "Hi",
        "max_output_tokens": 50,
        "service_tier": "default",
        "store": False,
        "reasoning": {"effort": "low"},
    }


def test_anthropic_request_without_a_system_prompt() -> None:
    assert build_body(ANTHROPIC, "", "Hi", 50) == {
        "model": "claude-haiku-5-5",
        "max_tokens": 50,
        "messages": [{"role": "user", "content": "Hi"}],
    }


def test_openai_input_total_is_split_into_kinds() -> None:
    usage = {
        "input_tokens": 100,
        "input_tokens_details": {"cached_tokens": 30, "cache_write_tokens": 20},
        "output_tokens": 9,
        "output_tokens_details": {"reasoning_tokens": 4},
    }
    answer = parse_answer("openai", openai_body("m", "hi", usage=usage))
    assert answer.usage == Usage(50, 30, 20, 0, 9, 4)


def test_anthropic_input_excludes_the_cache() -> None:
    usage = {
        "input_tokens": 50,
        "cache_read_input_tokens": 30,
        "cache_creation_input_tokens": 20,
        "cache_creation": {"ephemeral_1h_input_tokens": 5},
        "output_tokens": 9,
    }
    answer = parse_answer("anthropic", anthropic_body("m", "hi", usage=usage))
    assert answer.usage == Usage(50, 30, 15, 5, 9, 0)


def test_thinking_blocks_are_not_part_of_the_answer() -> None:
    content = [{"type": "thinking", "thinking": ""}, {"type": "text", "text": "hi"}]
    assert parse_answer("anthropic", anthropic_body("m", "", content=content)).text == "hi"


REFUSED = [{"type": "message", "content": [{"type": "refusal", "refusal": "I cannot."}]}]


@pytest.mark.parametrize(
    ("provider", "extra", "outcome"),
    [
        ("anthropic", {}, "ok"),
        ("anthropic", {"stop_reason": "refusal", "content": []}, "refusal"),
        ("anthropic", {"stop_reason": "max_tokens"}, "truncated"),
        ("openai", {}, "ok"),
        ("openai", {"output": REFUSED}, "refusal"),
        (
            "openai",
            {"status": "incomplete", "incomplete_details": {"reason": "max_output_tokens"}},
            "truncated",
        ),
        (
            "openai",
            {"status": "incomplete", "incomplete_details": {"reason": "content_filter"}},
            "refusal",
        ),
    ],
)
def test_outcomes(provider: str, extra: dict[str, Any], outcome: str) -> None:
    build = openai_body if provider == "openai" else anthropic_body
    assert parse_answer(provider, build("m", "hi", **extra)).outcome == outcome


@pytest.mark.parametrize("body", [{}, [], None, {"output": "text"}, {"content": [1]}])
def test_unexpected_shapes(body: Any) -> None:
    for provider in ("openai", "anthropic"):
        with pytest.raises(BadResponse):
            parse_answer(provider, body)


def test_only_mock_ids_are_labelled_as_mock() -> None:
    assert parse_answer("openai", openai_body("m", "hi")).is_mock
    assert not parse_answer("openai", openai_body("m", "hi", id="resp_0a1b")).is_mock
