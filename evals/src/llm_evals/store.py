"""Results on disk: one JSON object per line in results.jsonl, only ever appended to.

Line types, in the order they appear:
  run        first line: the suite, prices and settings
  started    a call is about to be sent, with the most it can cost
  released   that call was turned away before it reached a model, so it cost nothing
  answer     that call ended: the answer, its grades, cost and latency
  judgement  the judge compared two answers
  stopped    the run ended early, and why

A crash leaves a `started` line without an ending. That call may have been billed, so a resumed run
counts it at its highest possible cost.
"""

import json
from collections.abc import Iterator
from dataclasses import asdict, dataclass, field
from datetime import UTC, datetime
from decimal import Decimal
from pathlib import Path
from typing import Any, Literal

from llm_evals.errors import EvalError
from llm_evals.graders import Grade
from llm_evals.suite import Suite, parse_suite

FILE_NAME = "results.jsonl"
FORMAT = 1


@dataclass(frozen=True)
class CallResult:
    """What is known about one billed (or failed) call, for answers and judgements alike."""

    call_id: str
    charged: Decimal
    """Counts against --max-cost: the cost if known, else the highest possible one."""
    cost: Decimal | None = None
    """None means unknown. It is never shown or added up as zero."""
    latency_ms: int | None = None
    served_model: str | None = None
    request_id: str | None = None
    usage: dict[str, int] | None = None
    is_mock: bool = False
    error: str | None = None


@dataclass(frozen=True)
class AnswerRecord:
    model: str
    case: str
    trial: int
    outcome: Literal["ok", "refusal", "truncated", "error"]
    text: str
    grades: tuple[Grade, ...]
    call: CallResult

    @property
    def key(self) -> tuple[str, str, int]:
        return self.model, self.case, self.trial

    @property
    def passed(self) -> bool:
        """A refusal has no grades and counts as a failed answer. Errors are left out earlier."""
        return bool(self.grades) and all(g.passed for g in self.grades)


@dataclass(frozen=True)
class JudgementRecord:
    candidate: str
    case: str
    trial: int
    outcome: Literal["ok", "identical", "unusable", "error"]
    first_shown: Literal["baseline", "candidate"]
    winner: Literal["baseline", "candidate", "tie"] | None
    reason: str
    call: CallResult | None
    """None when both answers were identical and no judge was needed."""

    @property
    def key(self) -> tuple[str, str, int]:
        return self.candidate, self.case, self.trial


@dataclass
class Run:
    """Everything read back from a results file."""

    path: Path
    started_at: str
    trials: int
    price_version: str
    suite: Suite
    answers: dict[tuple[str, str, int], AnswerRecord] = field(default_factory=dict)
    judgements: dict[tuple[str, str, int], JudgementRecord] = field(default_factory=dict)
    charged: Decimal = Decimal(0)
    stopped: str | None = None
    """Why the latest attempt ended early, or None if it finished."""

    @property
    def is_mock(self) -> bool:
        return any(a.call.is_mock for a in self.answers.values())


class RunStore:
    def __init__(self, directory: Path) -> None:
        self.directory = directory
        self.file = directory / FILE_NAME

    @classmethod
    def create(cls, directory: Path, suite: Suite, trials: int, price_version: str) -> "RunStore":
        store = cls(directory)
        directory.mkdir(parents=True, exist_ok=True)
        if store.file.exists():
            raise EvalError(f"{store.file} already exists. Use --resume to continue it.")
        store._append(
            {
                "type": "run",
                "format": FORMAT,
                "started_at": now(),
                "trials": trials,
                "price_version": price_version,
                "suite_hash": suite.hash,
                "suite": suite.raw,
            }
        )
        return store

    def started(self, call_id: str, upper_bound: Decimal) -> None:
        self._append({"type": "started", "call_id": call_id, "upper_bound": upper_bound})

    def released(self, call_id: str) -> None:
        self._append({"type": "released", "call_id": call_id})

    def answer(self, record: AnswerRecord) -> None:
        self._append({"type": "answer", "at": now(), **asdict(record), "passed": record.passed})

    def judgement(self, record: JudgementRecord) -> None:
        self._append({"type": "judgement", "at": now(), **asdict(record)})

    def stopped(self, code: str, message: str) -> None:
        self._append({"type": "stopped", "at": now(), "code": code, "message": message})

    def read(self) -> Run:
        lines = self._lines()
        head = next(lines, None)
        if head is None or head.get("type") != "run" or head.get("format") != FORMAT:
            raise EvalError(f"{self.file} is not a results file this version can read.")
        run = Run(
            path=self.directory,
            started_at=head["started_at"],
            trials=head["trials"],
            price_version=head["price_version"],
            suite=parse_suite(head["suite"]),
        )
        open_calls: dict[str, Decimal] = {}
        for line in lines:
            match line["type"]:
                case "started":
                    open_calls[line["call_id"]] = Decimal(line["upper_bound"])
                    run.stopped = None
                case "released":
                    open_calls.pop(line["call_id"], None)
                case "answer":
                    answer = AnswerRecord(
                        model=line["model"],
                        case=line["case"],
                        trial=line["trial"],
                        outcome=line["outcome"],
                        text=line["text"],
                        grades=tuple(Grade(**g) for g in line["grades"]),
                        call=_call(line["call"]),
                    )
                    # A later line wins: it is the second try of a call that failed before.
                    run.answers[answer.key] = answer
                    run.charged += answer.call.charged
                    open_calls.pop(answer.call.call_id, None)
                case "judgement":
                    call = _call(line["call"]) if line["call"] else None
                    judgement = JudgementRecord(
                        candidate=line["candidate"],
                        case=line["case"],
                        trial=line["trial"],
                        outcome=line["outcome"],
                        first_shown=line["first_shown"],
                        winner=line["winner"],
                        reason=line["reason"],
                        call=call,
                    )
                    run.judgements[judgement.key] = judgement
                    if call:
                        run.charged += call.charged
                        open_calls.pop(call.call_id, None)
                case "stopped":
                    run.stopped = line["message"]
        run.charged += sum(open_calls.values(), Decimal(0))
        return run

    def _lines(self) -> Iterator[dict[str, Any]]:
        try:
            raw = self.file.read_text("utf-8").splitlines()
        except FileNotFoundError:
            raise EvalError(f"No results in {self.directory}.") from None
        for number, text in enumerate(raw, start=1):
            try:
                yield json.loads(text)
            except json.JSONDecodeError:
                # A crash in the middle of a write leaves half a line. `_append` starts a new one
                # after it, so it is safe to skip. Its `started` line still counts the cost.
                if not text.startswith("{"):
                    raise EvalError(f"{self.file} line {number} is damaged.") from None

    def _append(self, line: dict[str, Any]) -> None:
        text = json.dumps(line, ensure_ascii=False, default=str)
        with self.file.open("a+b") as file:
            if file.tell() > 0:
                file.seek(-1, 2)
                if file.read(1) != b"\n":
                    file.write(b"\n")
            file.write(text.encode() + b"\n")


def _call(raw: dict[str, Any]) -> CallResult:
    cost = raw["cost"]
    return CallResult(
        **{
            **raw,
            "charged": Decimal(raw["charged"]),
            "cost": None if cost is None else Decimal(cost),
        }
    )


def now() -> str:
    return datetime.now(UTC).isoformat(timespec="seconds")
