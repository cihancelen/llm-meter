from pathlib import Path
from typing import Any

import pytest

from llm_evals.errors import EvalError
from llm_evals.pricing import PriceBook
from llm_evals.runner import make_plan
from llm_evals.suite import load_suite, parse_suite
from tests.conftest import make_suite, raw_suite

EXAMPLE = Path(__file__).parents[1] / "suites/bug-triage.toml"


def test_the_example_suite_is_valid_and_every_model_has_a_price(prices: PriceBook) -> None:
    suite = load_suite(EXAMPLE)
    plan = make_plan(suite, prices, suite.trials, judge=True, run=None)
    assert plan.answer_calls == len(suite.cases) * suite.trials * len(suite.models)
    assert plan.judge_calls == len(suite.cases) * suite.trials * len(suite.candidates)


@pytest.mark.parametrize(
    ("overrides", "message"),
    [
        ({"basline": "x"}, "unknown key basline"),
        ({"baseline": "other"}, "not one of the models"),
        ({"trials": "3"}, "must be int"),
        ({"trials": 0}, "at least 1"),
        ({"margin": 5}, "between 0 and 1"),
        ({"min_cases": 2}, "at least 10"),
        ({"cases": []}, "no \\[\\[cases"),
        ({"cases": [{"id": "a", "input": "x", "expected": "y"}] * 2}, "unique"),
        ({"graders": []}, "add a grader"),
    ],
)
def test_mistakes_are_reported(overrides: dict[str, Any], message: str) -> None:
    with pytest.raises(EvalError, match=message):
        parse_suite(raw_suite(**overrides))


@pytest.mark.parametrize("key", ["max_tokens", "service_tier", "speed", "tools", "n"])
def test_params_cannot_get_around_the_cost_limit(key: str) -> None:
    models = raw_suite()["models"]
    models[0]["params"] = {key: 1}
    with pytest.raises(EvalError, match=key):
        parse_suite(raw_suite(models=models))


def test_the_hash_changes_with_the_content_only() -> None:
    assert make_suite().hash == make_suite().hash
    assert make_suite().hash != make_suite(system="Be brief.").hash


def test_changing_the_prompt_changes_every_case_fingerprint() -> None:
    before, after = make_suite(), make_suite(system="Be brief.")
    assert before.cases[0].fingerprint != after.cases[0].fingerprint
