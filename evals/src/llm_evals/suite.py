"""Suite files: the cases, how to grade them and which models to compare."""

import hashlib
import json
import tomllib
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from llm_evals.errors import EvalError
from llm_evals.graders import Grader, build_grader

PROVIDERS = ("openai", "anthropic")

# Below this, a bootstrap over cases says more about luck than about the models.
SMALLEST_MIN_CASES = 10

# Parameters that would bypass the cost limit, change the price or break reading the answer.
RESERVED_PARAMS = frozenset(
    {
        "background",
        "cache_control",
        "container",
        "context_management",
        "conversation",
        "fallbacks",
        "inference_geo",
        "input",
        "instructions",
        "max_completion_tokens",
        "max_output_tokens",
        "max_tokens",
        "mcp_servers",
        "messages",
        "model",
        "n",
        "previous_response_id",
        "prompt",
        "prompt_cache_options",
        "service_tier",
        "speed",
        "store",
        "stream",
        "system",
        "thread",
        "tool_choice",
        "tools",
    }
)


@dataclass(frozen=True)
class Model:
    """One contender. `name` lets a suite compare the same model id with different parameters."""

    name: str
    id: str
    provider: str
    params: dict[str, Any]


@dataclass(frozen=True)
class Case:
    id: str
    input: str
    graders: tuple[Grader, ...]
    fingerprint: str


@dataclass(frozen=True)
class JudgeSpec:
    model: Model
    criteria: str
    max_output_tokens: int


@dataclass(frozen=True)
class Suite:
    name: str
    description: str
    feature: str
    system: str
    trials: int
    max_output_tokens: int
    margin: float
    min_cases: int
    seed: int
    baseline: str
    models: tuple[Model, ...]
    cases: tuple[Case, ...]
    judge: JudgeSpec | None
    raw: dict[str, Any]
    """The parsed file. Stored with the results so a report never depends on a file that changed."""

    @property
    def hash(self) -> str:
        return fingerprint(self.raw)

    @property
    def candidates(self) -> tuple[Model, ...]:
        return tuple(m for m in self.models if m.name != self.baseline)


def fingerprint(value: Any) -> str:
    text = json.dumps(value, sort_keys=True, ensure_ascii=False, default=str)
    return hashlib.sha256(text.encode()).hexdigest()


def load_suite(path: Path) -> Suite:
    try:
        raw = tomllib.loads(path.read_text("utf-8"))
    except FileNotFoundError:
        raise EvalError(f"Suite not found: {path}") from None
    except (tomllib.TOMLDecodeError, UnicodeDecodeError) as error:
        raise EvalError(f"{path} is not valid TOML: {error}") from None
    return parse_suite(raw)


def parse_suite(raw: dict[str, Any]) -> Suite:
    top = _Table(raw, "suite")
    name = top.text("name")
    system = top.text("system", "")
    shared_graders = top.tables("graders")
    max_output_tokens = top.integer("max_output_tokens", minimum=16)

    models = tuple(_parse_model(t) for t in top.tables("models"))
    _unique([m.name for m in models], "model name")
    if len(models) < 2:
        raise EvalError("suite: list at least two [[models]] to compare.")
    baseline = top.text("baseline")
    if baseline not in [m.name for m in models]:
        raise EvalError(f"suite: baseline '{baseline}' is not one of the models.")

    cases = tuple(_parse_case(t, system, shared_graders) for t in top.tables("cases"))
    _unique([c.id for c in cases], "case id")
    if not cases:
        raise EvalError("suite: there are no [[cases]].")

    judge = None
    if (table := top.take("judge", dict, None)) is not None:
        judge = _parse_judge(_Table(table, "judge"))

    margin = top.number("margin", 0.05)
    if not 0 < margin < 1:
        raise EvalError("suite: margin must be between 0 and 1, for example 0.05.")

    suite = Suite(
        name=name,
        description=top.text("description", ""),
        feature=top.text("feature", "evals"),
        system=system,
        trials=top.integer("trials", 3),
        max_output_tokens=max_output_tokens,
        margin=margin,
        min_cases=top.integer("min_cases", 20, minimum=SMALLEST_MIN_CASES),
        seed=top.integer("seed", 1, minimum=0),
        baseline=baseline,
        models=models,
        cases=cases,
        judge=judge,
        raw=raw,
    )
    top.finish()
    if len(suite.feature) > 128:
        raise EvalError("suite: the gateway accepts at most 128 characters for `feature`.")
    return suite


def _parse_model(table: "_Table") -> Model:
    provider = table.text("provider")
    if provider not in PROVIDERS:
        raise EvalError(f"{table.where}: provider must be one of {', '.join(PROVIDERS)}.")
    model_id = table.text("id")
    params: dict[str, Any] = table.take("params", dict, {})
    if reserved := sorted(RESERVED_PARAMS & params.keys()):
        raise EvalError(
            f"{table.where}: {', '.join(reserved)} cannot be set in params, because the tool "
            "controls them or they change what a call costs."
        )
    model = Model(table.text("name", model_id), model_id, provider, params)
    table.finish()
    return model


def _parse_judge(table: "_Table") -> JudgeSpec:
    criteria = table.text("criteria")
    max_output_tokens = table.integer("max_output_tokens", 2000, minimum=16)
    return JudgeSpec(_parse_model(table), criteria, max_output_tokens)


def _parse_case(table: "_Table", system: str, shared: list["_Table"]) -> Case:
    case_id = table.text("id")
    text = table.text("input")
    expected = table.take("expected", object, None)
    specs = [t.raw for t in (*shared, *table.tables("graders"))]
    if not specs:
        raise EvalError(f"case '{case_id}': add a grader, on the case or for the whole suite.")
    graders = tuple(build_grader(spec, expected, f"case '{case_id}'") for spec in specs)
    table.finish()
    content = {"system": system, "input": text, "expected": expected, "graders": specs}
    return Case(case_id, text, graders, fingerprint(content))


def _unique(values: list[str], what: str) -> None:
    if repeated := sorted({v for v in values if values.count(v) > 1}):
        raise EvalError(f"suite: every {what} must be unique. Repeated: {', '.join(repeated)}.")


_REQUIRED: Any = object()


class _Table:
    """Reads a TOML table and complains about wrong types and misspelt keys."""

    def __init__(self, raw: dict[str, Any], where: str) -> None:
        self.raw = raw
        self.where = where
        self._unread = set(raw)

    def take(self, key: str, kind: type, default: Any = _REQUIRED) -> Any:
        self._unread.discard(key)
        if key not in self.raw:
            if default is _REQUIRED:
                raise EvalError(f"{self.where}: `{key}` is missing.")
            return default
        value = self.raw[key]
        if not isinstance(value, kind) or (isinstance(value, bool) and kind is not object):
            raise EvalError(f"{self.where}: `{key}` must be {kind.__name__}, got {value!r}.")
        return value

    def text(self, key: str, default: str = _REQUIRED) -> str:
        value: str = self.take(key, str, default)
        if default is _REQUIRED and not value.strip():
            raise EvalError(f"{self.where}: `{key}` is empty.")
        return value

    def integer(self, key: str, default: int = _REQUIRED, *, minimum: int = 1) -> int:
        value: int = self.take(key, int, default)
        if value < minimum:
            raise EvalError(f"{self.where}: `{key}` must be at least {minimum}.")
        return value

    def number(self, key: str, default: float) -> float:
        return float(self.take(key, int if isinstance(self.raw.get(key), int) else float, default))

    def tables(self, key: str) -> list["_Table"]:
        items = self.take(key, list, [])
        if not all(isinstance(item, dict) for item in items):
            raise EvalError(f"{self.where}: write `{key}` as [[{key}]] tables.")
        return [
            _Table(item, f"{key} '{item.get('id', index + 1)}'") for index, item in enumerate(items)
        ]

    def finish(self) -> None:
        if self._unread:
            raise EvalError(f"{self.where}: unknown key {', '.join(sorted(self._unread))}.")
