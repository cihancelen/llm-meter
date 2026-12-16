# Perplexity

LLM Meter forwards Perplexity's Sonar Chat Completions and records each call per user and feature. Requests and
answers, including `citations` and `search_results`, pass through unchanged, streamed or not.

```ts
// Before: fetch('https://api.perplexity.ai/chat/completions', { headers: { Authorization: `Bearer ${PERPLEXITY_API_KEY}` } })
fetch('https://meter.example.com/perplexity/chat/completions', {
  method: 'POST',
  headers: {
    Authorization: `Bearer ${METER_KEY}`,
    'Content-Type': 'application/json',
    'X-Meter-User': user.id,
    'X-Meter-Feature': 'market-research',
  },
  body: JSON.stringify({ model: 'sonar-pro', messages, web_search_options: { search_context_size: 'high' } }),
})
```

`/perplexity/v1/sonar` works too. It is the same endpoint under its newer name. Everything else under `/perplexity` is
refused, including the Agent API (`/v1/agent`, `/v1/responses`) and asynchronous requests, because the gateway cannot
meter them.

## What the documentation says (checked on 16 December 2026)

- Perplexity ended support for Sonar Chat Completions on 27 September 2026. Synchronous and streaming requests "keep
  working: they are being reformulated as Agent API requests", rolled out model by model. Asynchronous Sonar requests no
  longer work. Source: <https://docs.perplexity.ai/docs/agent-api/migrate-from-sonar/overview>
- The [pricing page](https://docs.perplexity.ai/getting-started/pricing) no longer lists any Sonar model. It also has
  no request fees by search context size, and the default `search_context_size` is no longer documented anywhere.
  What a reformulated request costs is not documented either.
- Errors use OpenAI's shape. A 429 carries `Retry-After`. Source:
  <https://docs.perplexity.ai/docs/admin/rate-limits-usage-tiers>

**So `pricing.json` has no Sonar price.** The figures that circulate, including those in client code, come from the
old pricing page and cannot be checked against an official page today. Outside Development, Sonar requests are
therefore refused with `unpriced_model`, like any model without a price. In Development they are forwarded and shown
as requests of unknown cost.

## How cost is calculated once a model has a price

Add the model under `perplexity` in [`pricing.json`](../src/LlmMeter.Gateway/Pricing/pricing.json). Only use figures
from a page you trust, and update `sourceUrl` and `checkedOn`:

```json
{
  "id": "sonar-pro",
  "requestFeePerThousand": { "low": 6, "medium": 10, "high": 14 },
  "tiers": { "standard": { "rates": { "input": 3, "output": 15 } } }
}
```

These numbers are only an example of the format. The cost is then:

```
input tokens × input rate + output tokens × output rate   (per million)
+ requestFeePerThousand[size] / 1000                      (once per request)
```

- **Size.** The gateway takes the size from `usage.search_context_size` in the response. If the response has none, it
  uses the size from the request's `web_search_options.search_context_size`. If the request has none either, it uses
  the model's `defaultSearchContext`. Set that field only if Perplexity documents a default. Otherwise such a request
  has an unknown cost, not a guessed one.
- **Budgets** reserve the same sum before the call: estimated input, the output limit (at most
  `Proxy__MaxReservedOutputTokens`) and the fee. Parallel searches cannot all pass a limit that only their token cost
  would fit under.
- **Other units.** If a response reports `citation_tokens`, `num_search_queries` or `reasoning_tokens`, the cost is
  unknown. These units have no price in the file.
- **Missing usage.** If no usage comes back, a non-streamed answer has an unknown cost and its reservation counts
  against budgets. A stream is estimated from its length and marked as an estimate.
- **Errors and 429s** from Perplexity reach the client unchanged and cost nothing.

## The cost Perplexity states itself

Responses may contain `usage.cost.total_cost`. The gateway stores it (`provider_reported_cost_usd`), shows it in the
request details as "not counted", and adds a note when it differs from the calculated cost by more than 1%. It never
counts as the cost, for three reasons:

- It is a field of an API whose documentation has been withdrawn. What it includes after the switch to the Agent API
  is not documented.
- Budgets need a price before the call. A number that arrives after the call cannot make that reservation.
- The gateway keeps one rule for every provider: prices from a file with a source, so totals can be checked against
  the invoice.
