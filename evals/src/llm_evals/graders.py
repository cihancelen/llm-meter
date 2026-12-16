"""Deterministic graders. Each one looks at an answer and says pass or fail, with a reason.

Every grader can look at the whole answer or, with `field`, at one property of a JSON answer.
"""

import json
import re
from collections.abc import Callable
from dataclasses import dataclass
from decimal import Decimal, InvalidOperation
from typing import Any

from jsonschema.exceptions import SchemaError
from jsonschema.validators import validator_for

from llm_evals.errors import EvalError

NUMBER = re.compile(r"[-+]?\d[\d,]*(?:\.\d+)?(?:[eE][-+]?\d+)?")
CODE_FENCE = re.compile(r"\A```(?:json)?\s*\n(.*?)\n?```\Z", re.DOTALL)


@dataclass(frozen=True)
class Grade:
    grader: str
    passed: bool
    detail: str = ""


class Mismatch(Exception):
    """Raised by a check to fail the answer with a reason."""


@dataclass(frozen=True)
class Grader:
    label: str
    check: Callable[[Any], None]
    field: str | None = None
    wants_json: bool = False

    def grade(self, answer: str) -> Grade:
        try:
            self.check(self._select(answer))
        except Mismatch as mismatch:
            return Grade(self.label, False, str(mismatch))
        return Grade(self.label, True)

    def _select(self, answer: str) -> Any:
        if self.field is None and not self.wants_json:
            return answer
        value = parse_json(answer)
        if self.field is None:
            return value
        if not isinstance(value, dict) or self.field not in value:
            raise Mismatch(f"the answer has no field '{self.field}'")
        return value[self.field]


def parse_json(answer: str) -> Any:
    """Accepts bare JSON or one fenced block around it, but no text before or after."""
    text = answer.strip()
    if fenced := CODE_FENCE.match(text):
        text = fenced[1]
    try:
        return json.loads(text)
    except json.JSONDecodeError as error:
        raise Mismatch(f"the answer is not valid JSON: {error}") from None


def build_grader(spec: dict[str, Any], expected: Any, where: str) -> Grader:
    """Turn one [[graders]] table into a grader. Without `value`, the case's `expected` is used."""
    options = dict(spec)
    kind = options.pop("type", None)
    if kind not in BUILDERS:
        raise EvalError(f"{where}: unknown grader type {kind!r}. Use one of {', '.join(BUILDERS)}.")
    field = options.pop("field", None)

    if kind not in ("regex", "json_schema") and "value" not in options:
        value = expected.get(field) if field and isinstance(expected, dict) else expected
        if value is None:
            raise EvalError(f"{where}: grader '{kind}' needs a `value`, or `expected` on the case.")
        options["value"] = value

    try:
        check = BUILDERS[kind](**options)
    except TypeError:
        raise EvalError(f"{where}: wrong options for grader '{kind}': {sorted(options)}") from None
    except (re.error, SchemaError, InvalidOperation, ValueError) as error:
        raise EvalError(f"{where}: grader '{kind}' is not valid: {error}") from None
    label = f"{kind}:{field}" if field else kind
    return Grader(label, check, field, wants_json=kind == "json_schema")


def _exact(*, value: Any, ignore_case: bool = False) -> Callable[[Any], None]:
    def normalise(item: Any) -> Any:
        if not isinstance(item, str):
            return item
        return item.strip().casefold() if ignore_case else item.strip()

    def check(actual: Any) -> None:
        # Comparing types as well keeps True from matching 1.
        same_type = isinstance(actual, bool) == isinstance(value, bool)
        if not same_type or normalise(actual) != normalise(value):
            raise Mismatch(f"expected {value!r}, got {_short(actual)}")

    return check


def _contains(*, value: str | list[str], ignore_case: bool = False) -> Callable[[Any], None]:
    needles = [value] if isinstance(value, str) else value
    if not needles or not all(isinstance(n, str) and n for n in needles):
        raise ValueError("value must be a text or a list of texts")

    def check(actual: Any) -> None:
        text = _text(actual)
        haystack = text.casefold() if ignore_case else text
        missing = [n for n in needles if (n.casefold() if ignore_case else n) not in haystack]
        if missing:
            raise Mismatch(f"missing {', '.join(map(repr, missing))}")

    return check


def _regex(*, pattern: str, ignore_case: bool = False) -> Callable[[Any], None]:
    compiled = re.compile(pattern, re.IGNORECASE if ignore_case else 0)

    def check(actual: Any) -> None:
        if not compiled.search(_text(actual)):
            raise Mismatch(f"no match for /{pattern}/ in {_short(actual)}")

    return check


def _numeric(
    *, value: Any, tolerance: Any = 0, relative_tolerance: Any = 0
) -> Callable[[Any], None]:
    target = Decimal(str(value))
    allowed = max(Decimal(str(tolerance)), abs(target) * Decimal(str(relative_tolerance)))

    def check(actual: Any) -> None:
        found = _single_number(actual)
        if abs(found - target) > allowed:
            raise Mismatch(f"expected {target} ± {allowed}, got {found}")

    return check


def _json_schema(*, schema: dict[str, Any]) -> Callable[[Any], None]:
    validator_class = validator_for(schema)
    validator_class.check_schema(schema)
    validator = validator_class(schema)

    def check(actual: Any) -> None:
        if error := next(iter(validator.iter_errors(actual)), None):
            raise Mismatch(f"{error.json_path}: {error.message}")

    return check


BUILDERS: dict[str, Callable[..., Callable[[Any], None]]] = {
    "exact": _exact,
    "contains": _contains,
    "regex": _regex,
    "numeric": _numeric,
    "json_schema": _json_schema,
}


def _single_number(actual: Any) -> Decimal:
    if isinstance(actual, int | float) and not isinstance(actual, bool):
        return Decimal(str(actual))
    numbers = NUMBER.findall(_text(actual))
    if len(numbers) != 1:
        # Picking one of several would reward an answer that hedges.
        raise Mismatch(f"expected exactly one number, found {len(numbers)} in {_short(actual)}")
    return Decimal(numbers[0].replace(",", ""))


def _text(actual: Any) -> str:
    return actual if isinstance(actual, str) else json.dumps(actual, ensure_ascii=False)


def _short(actual: Any, limit: int = 120) -> str:
    text = repr(actual)
    return text if len(text) <= limit else text[: limit - 1] + "…"
