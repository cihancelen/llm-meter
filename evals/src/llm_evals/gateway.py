"""HTTP calls to the LLM Meter gateway, including which failures are worth another try.

The provider SDKs are not used on purpose. They retry on their own, and a retry this tool does not
know about is money the cost limit does not see.
"""

import asyncio
import json
import random
import time
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from typing import Any

import httpx

from llm_evals import __version__
from llm_evals.errors import CallFailed, StopRun
from llm_evals.providers import ANTHROPIC_VERSION, PATHS

MAX_ATTEMPTS = 6
LONGEST_WAIT_SECONDS = 90.0  # The gateway's own rate limit window is one minute.
USER = "llm-evals"

# X-Meter-Error codes after which every further call would fail the same way.
STOP_CODES = {"budget_exceeded", "invalid_gateway_key", "provider_not_configured"}
STOP_CODES |= {"provider_rejected_key", "endpoint_not_supported", "invalid_attribution"}


@dataclass(frozen=True)
class Reply:
    body: Any
    latency_ms: int
    request_id: str | None
    """The gateway's id for this call, to find it in the LLM Meter usage records."""


class GatewayClient:
    def __init__(
        self,
        base_url: str,
        key: str,
        feature: str,
        *,
        transport: httpx.AsyncBaseTransport | None = None,
        sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
    ) -> None:
        self._sleep = sleep
        self._http = httpx.AsyncClient(
            base_url=base_url,
            transport=transport,
            # Answers are not streamed, so a long silence is normal.
            timeout=httpx.Timeout(600, connect=10),
            headers={
                "User-Agent": f"llm-evals/{__version__}",
                "X-Meter-User": USER,
                "X-Meter-Feature": feature,
            },
        )
        self._auth = {
            "openai": {"Authorization": f"Bearer {key}"},
            "anthropic": {"x-api-key": key, "anthropic-version": ANTHROPIC_VERSION},
        }

    async def __aenter__(self) -> "GatewayClient":
        return self

    async def __aexit__(self, *_: object) -> None:
        await self._http.aclose()

    async def send(self, provider: str, content: bytes) -> Reply:
        """Send one request. Raises CallFailed for this call, or StopRun for the whole run."""
        headers = self._auth[provider] | {"Content-Type": "application/json"}
        for attempt in range(1, MAX_ATTEMPTS + 1):
            last = attempt == MAX_ATTEMPTS
            started = time.perf_counter()
            try:
                response = await self._http.post(PATHS[provider], content=content, headers=headers)
            except (httpx.ConnectError, httpx.ConnectTimeout) as error:
                if last:
                    raise StopRun(
                        "gateway_unreachable",
                        f"No connection to the gateway at {self._http.base_url}: {error}",
                    ) from None
                await self._sleep(_backoff(attempt))
                continue
            except httpx.TransportError as error:
                # The request was sent, so the model may have run. Trying again could pay twice.
                raise CallFailed("connection_lost", repr(error), maybe_billed=True) from None

            latency_ms = round((time.perf_counter() - started) * 1000)
            if response.is_success:
                try:
                    body = response.json()
                except ValueError:
                    raise CallFailed("bad_response", "not JSON", maybe_billed=True) from None
                return Reply(body, latency_ms, response.headers.get("X-Meter-Request-Id"))

            failure = _Failure.read(response)
            if failure.stops_run:
                raise StopRun(failure.code, failure.message)
            wait = failure.retry_after if failure.retry_after is not None else _backoff(attempt)
            if not failure.can_retry or last or wait > LONGEST_WAIT_SECONDS:
                raise CallFailed(failure.code, failure.message, maybe_billed=failure.maybe_billed)
            await self._sleep(wait)
        raise AssertionError("unreachable")


@dataclass(frozen=True)
class _Failure:
    """An error response, and what it means for this call and for the run."""

    code: str
    message: str
    stops_run: bool
    can_retry: bool
    maybe_billed: bool
    retry_after: float | None

    @classmethod
    def read(cls, response: httpx.Response) -> "_Failure":
        error = _error_object(response)
        status = response.status_code
        # Only the gateway sets this header, which tells its 429 for a budget from a rate limit.
        meter_code = response.headers.get("X-Meter-Error")
        code = meter_code or error.get("code") or error.get("type") or f"http_{status}"

        hint = response.headers.get("x-should-retry")
        can_retry = hint == "true" or (hint != "false" and (status == 429 or status >= 500))
        # The gateway says "do not retry" when a request was sent but its answer was lost.
        lost = meter_code in ("provider_timeout", "provider_unreachable") and hint != "true"
        return cls(
            code=str(code),
            message=f"HTTP {status}: {error.get('message') or response.reason_phrase}",
            stops_run=meter_code in STOP_CODES or code == "insufficient_quota",
            can_retry=can_retry and not lost,
            maybe_billed=lost,
            retry_after=_seconds(response.headers.get("Retry-After")),
        )


def _error_object(response: httpx.Response) -> dict[str, Any]:
    try:
        error = response.json()["error"]
    except (ValueError, KeyError, TypeError):
        return {}
    return error if isinstance(error, dict) else {}


def _seconds(header: str | None) -> float | None:
    try:
        return max(0.0, float(header)) if header else None
    except ValueError:
        return None  # An HTTP date. Neither provider sends one, so plain backoff is good enough.


def _backoff(attempt: int) -> float:
    """Exponential, with jitter so parallel calls do not come back all at once."""
    delay = min(30.0, 2.0 ** (attempt - 1))
    return delay * random.uniform(0.5, 1.0)


def encode(body: dict[str, Any]) -> bytes:
    return json.dumps(body, ensure_ascii=False, separators=(",", ":")).encode()
