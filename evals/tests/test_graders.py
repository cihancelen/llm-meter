from typing import Any

import pytest

from llm_evals.errors import EvalError
from llm_evals.graders import build_grader


def passes(spec: dict[str, Any], answer: str, expected: Any = None) -> bool:
    return build_grader(spec, expected, "case 'x'").grade(answer).passed


@pytest.mark.parametrize(
    ("spec", "answer", "expected"),
    [
        ({"type": "exact", "value": "yes"}, " yes\n", True),
        ({"type": "exact", "value": "yes"}, "Yes", False),
        ({"type": "exact", "value": "yes", "ignore_case": True}, "YES", True),
        ({"type": "exact", "value": 1, "field": "n"}, '{"n": true}', False),
        ({"type": "contains", "value": ["log", "error"]}, "error in log", True),
        ({"type": "contains", "value": ["log", "error"]}, "only log", False),
        ({"type": "regex", "pattern": r"^BUG-\d+$"}, "BUG-12", True),
        ({"type": "regex", "pattern": r"^BUG-\d+$"}, "see BUG-12", False),
        ({"type": "numeric", "value": 10, "tolerance": 0.5}, "about 10.5 ms", True),
        ({"type": "numeric", "value": 10, "tolerance": 0.5}, "10.51", False),
        ({"type": "numeric", "value": 1000, "relative_tolerance": 0.01}, "1,010", True),
        ({"type": "numeric", "value": 10}, "10 or 20", False),
        ({"type": "numeric", "value": 10}, "ten", False),
        ({"type": "numeric", "value": 3, "field": "n"}, '{"n": 3.0}', True),
    ],
)
def test_text_and_number_graders(spec: dict[str, Any], answer: str, expected: bool) -> None:
    assert passes(spec, answer) is expected


SCHEMA = {
    "type": "json_schema",
    "schema": {
        "type": "object",
        "required": ["severity"],
        "properties": {"severity": {"enum": ["major", "minor"]}},
    },
}


@pytest.mark.parametrize(
    ("answer", "expected"),
    [
        ('{"severity": "major"}', True),
        ('```json\n{"severity": "major"}\n```', True),
        ('Sure! {"severity": "major"}', False),
        ('{"severity": "huge"}', False),
        ("{}", False),
        ("", False),
    ],
)
def test_json_schema(answer: str, expected: bool) -> None:
    assert passes(SCHEMA, answer) is expected


def test_field_takes_its_value_from_expected() -> None:
    spec = {"type": "exact", "field": "area"}
    assert passes(spec, '{"area": "ui"}', {"area": "ui"})
    assert not passes(spec, '{"area": "auth"}', {"area": "ui"})


def test_a_failed_grade_says_why() -> None:
    grade = build_grader({"type": "exact", "value": "a", "field": "x"}, None, "").grade("{}")
    assert grade.detail == "the answer has no field 'x'"


@pytest.mark.parametrize(
    "spec",
    [
        {"type": "vibes"},
        {"type": "exact"},
        {"type": "regex", "pattern": "("},
        {"type": "exact", "value": "a", "ignorecase": True},
        {"type": "numeric", "value": "many"},
        {"type": "contains", "value": []},
        {"type": "json_schema", "schema": {"type": "no such type"}},
    ],
)
def test_mistakes_in_a_grader_are_found_before_any_call(spec: dict[str, Any]) -> None:
    with pytest.raises(EvalError, match="case 'x'"):
        build_grader(spec, None, "case 'x'")
