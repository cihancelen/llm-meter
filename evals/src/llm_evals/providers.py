"""The two request formats: OpenAI Responses and Anthropic Messages.

Both functions are pure, so the formats can be tested without HTTP. Checked against the provider
documentation on 2026-12-16:
https://developers.openai.com/api/reference/resources/responses/methods/create
https://platform.claude.com/docs/en/api/messages/create
"""

from dataclasses import dataclass
from typing import Any, Literal

from llm_evals.pricing import Usage
from llm_evals.suite import Model

Outcome = Literal["ok", "refusal", "truncated"]

PATHS = {"openai": "/openai/v1/responses", "anthropic": "/anthropic/v1/messages"}
ANTHROPIC_VERSION = "2026-10-21"

# Fixed ids used by LlmMeter.MockUpstream and by `llm-evals demo`. A real provider never sends them,
# so mock results are recognised and labelled without anyone having to remember a flag.
MOCK_RESPONSE_IDS = frozenset({"resp_mock", "msg_mock"})


class BadResponse(Exception):
    """The provider answered with success, but not in the documented shape."""


@dataclass(frozen=True)
class Answer:
    text: str
    outcome: Outcome
    served_model: str
    usage: Usage | None
    """None when the response carries no usage, which makes its cost unknown."""
    tier: str = "standard"
    us_inference: bool = False
    is_mock: bool = False


def build_body(model: Model, system: str, text: str, max_output_tokens: int) -> dict[str, Any]:
    if model.provider == "openai":
        body: dict[str, Any] = {
            "model": model.id,
            "input": text,
            "max_output_tokens": max_output_tokens,
            # "auto" could pick a dearer tier from the project settings.
            "service_tier": "default",
            # Otherwise OpenAI keeps the response for later retrieval.
            "store": False,
        }
        if system:
            body["instructions"] = system
    else:
        body = {
            "model": model.id,
            "max_tokens": max_output_tokens,
            "messages": [{"role": "user", "content": text}],
        }
        if system:
            body["system"] = system
    return body | model.params


def parse_answer(provider: str, body: Any) -> Answer:
    try:
        return _parse_openai(body) if provider == "openai" else _parse_anthropic(body)
    except (KeyError, TypeError, AttributeError) as error:
        raise BadResponse(f"unexpected response shape: {error!r}") from None


def _parse_openai(body: dict[str, Any]) -> Answer:
    parts = [
        part for item in body["output"] if item["type"] == "message" for part in item["content"]
    ]
    text = "".join(part["text"] for part in parts if part["type"] == "output_text")
    refusals = [part["refusal"] for part in parts if part["type"] == "refusal"]
    reason = (body.get("incomplete_details") or {}).get("reason")

    outcome: Outcome = "ok"
    if refusals or reason == "content_filter":
        outcome, text = "refusal", text or " ".join(refusals)
    elif body["status"] == "incomplete":
        outcome = "truncated"
    elif body["status"] != "completed":
        raise BadResponse(f"response status is '{body['status']}'")

    usage = None
    if counts := body.get("usage"):
        details = counts.get("input_tokens_details") or {}
        cached = details.get("cached_tokens") or 0
        written = details.get("cache_write_tokens") or 0
        long_lived = (details.get("cache_write_tokens_details") or {}).get("ttl_12h_tokens") or 0
        usage = Usage(
            # OpenAI's input total includes the cached and cache-write tokens.
            input=max(0, counts["input_tokens"] - cached - written),
            cached_input=cached,
            cache_write_short=max(0, written - long_lived),
            cache_write_long=long_lived,
            output=counts["output_tokens"],
            reasoning=(counts.get("output_tokens_details") or {}).get("reasoning_tokens") or 0,
        )
    tier = body.get("service_tier")
    return Answer(
        text=text,
        outcome=outcome,
        served_model=body["model"],
        usage=usage,
        tier={None: "standard", "default": "standard", "auto": "standard", "priority": "fast"}.get(
            tier, str(tier)
        ),
        is_mock=body.get("id") in MOCK_RESPONSE_IDS,
    )


def _parse_anthropic(body: dict[str, Any]) -> Answer:
    text = "".join(block["text"] for block in body["content"] if block["type"] == "text")
    stop_reason = body["stop_reason"]
    outcome: Outcome = "ok"
    if stop_reason == "refusal":
        outcome = "refusal"
    elif stop_reason in ("max_tokens", "model_context_window_exceeded"):
        outcome = "truncated"

    usage = None
    counts = body.get("usage")
    # More than one iteration means several model runs were billed. The tool never asks for that.
    if counts and len(counts.get("iterations") or []) <= 1:
        written = counts.get("cache_creation_input_tokens") or 0
        long_lived = (counts.get("cache_creation") or {}).get("ephemeral_1h_input_tokens") or 0
        usage = Usage(
            input=counts["input_tokens"],
            cached_input=counts.get("cache_read_input_tokens") or 0,
            cache_write_short=max(0, written - long_lived),
            cache_write_long=long_lived,
            output=counts["output_tokens"],
            reasoning=(counts.get("output_tokens_details") or {}).get("thinking_tokens") or 0,
        )
    return Answer(
        text=text,
        outcome=outcome,
        served_model=body["model"],
        usage=usage,
        tier=(counts or {}).get("speed") or "standard",
        us_inference=(counts or {}).get("inference_geo") == "us",
        is_mock=body.get("id") in MOCK_RESPONSE_IDS,
    )
