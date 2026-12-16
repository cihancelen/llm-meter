"""A stand-in for the gateway that runs inside this process, for `llm-evals demo` and the tests.

It answers with the expected values from the suite and gets some of them wrong on purpose. How
often is decided by a model's position in the suite, not by its name: this is theatre, not data.
"""

import asyncio
import json
import random
from collections import Counter
from typing import Any

import httpx

from llm_evals.judge import SYSTEM as JUDGE_SYSTEM
from llm_evals.suite import Suite

MISTAKE_RATES = (0.04, 0.08, 0.45)


class DemoGateway(httpx.AsyncBaseTransport):
    def __init__(self, suite: Suite) -> None:
        self._expected = {c["input"]: c.get("expected") for c in suite.raw["cases"]}
        self._positions = {m.id: i for i, m in enumerate(suite.models)}
        self._seed = suite.seed
        self._seen: Counter[bytes] = Counter()

    async def handle_async_request(self, request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content)
        position = self._positions.get(body["model"], 0)
        # Seeded by the request, so parallel calls give the same answers in every run.
        self._seen[request.content] += 1
        dice = random.Random(f"{self._seed}/{self._seen[request.content]}/{request.content!r}")
        await asyncio.sleep(dice.uniform(0.004, 0.012) / (position + 1))
        if JUDGE_SYSTEM in (body.get("system"), body.get("instructions")):
            text = json.dumps({"reason": "scripted", "winner": dice.choice(["A", "B", "tie"])})
        else:
            text = self._answer(body, MISTAKE_RATES[min(position, len(MISTAKE_RATES) - 1)], dice)
        tokens = {
            "input_tokens": len(request.content) // 4,
            "output_tokens": len(text) // 3 + 20,
        }
        respond = openai_body if request.url.path.startswith("/openai") else anthropic_body
        return httpx.Response(200, json=respond(body["model"], text, **tokens))

    def _answer(self, body: dict[str, Any], mistake_rate: float, dice: random.Random) -> str:
        prompt = body["input"] if "input" in body else body["messages"][0]["content"]
        expected = self._expected.get(prompt)
        if dice.random() >= mistake_rate:
            return expected if isinstance(expected, str) else json.dumps(expected)
        # A mistake is the right answer to a different case, so it still looks plausible.
        other = dice.choice([e for e in self._expected.values() if e != expected] or [""])
        return other if isinstance(other, str) else json.dumps(other)


def openai_body(
    model: str, text: str, *, input_tokens: int = 100, output_tokens: int = 20, **extra: Any
) -> dict[str, Any]:
    return {
        "id": "resp_mock",
        "object": "response",
        "status": "completed",
        "model": model,
        "output": [{"type": "message", "content": [{"type": "output_text", "text": text}]}],
        "service_tier": "default",
        "usage": {"input_tokens": input_tokens, "output_tokens": output_tokens},
    } | extra


def anthropic_body(
    model: str, text: str, *, input_tokens: int = 100, output_tokens: int = 20, **extra: Any
) -> dict[str, Any]:
    return {
        "id": "msg_mock",
        "type": "message",
        "model": model,
        "content": [{"type": "text", "text": text}],
        "stop_reason": "end_turn",
        "usage": {
            "input_tokens": input_tokens,
            "output_tokens": output_tokens,
            "speed": "standard",
        },
    } | extra
