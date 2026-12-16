# Perplexity

LLM Meter forwards two Perplexity APIs and records each call per user and feature. Requests and answers pass through
unchanged, streamed or not.

| API | Gateway path | Price |
|---|---|---|
| Agent API | `/perplexity/v1/agent`, `/perplexity/v1/responses` | Tokens per model plus tool fees, from the published prices |
| Sonar Chat Completions | `/perplexity/chat/completions`, `/perplexity/v1/sonar` | None: Perplexity no longer publishes one |

Everything else under `/perplexity` is refused, including background runs, retrieving or cancelling a run, batches and
the Search API, because the gateway cannot meter them.

## Agent API

```ts
// Before: new Perplexity({ apiKey: process.env.PERPLEXITY_API_KEY })
const client = new Perplexity({ apiKey: process.env.METER_KEY, baseURL: 'https://meter.example.com/perplexity' })

const response = await client.responses.create(
  { effort: 'low', input: 'What changed in the EU AI Act this month?' },
  { headers: { 'X-Meter-User': user.id, 'X-Meter-Feature': 'news-digest' } },
)
```

OpenAI's SDK works too, with `baseURL: 'https://meter.example.com/perplexity/v1'` and `client.responses.create`.

### What a run costs

All prices are in [`pricing.json`](../src/LlmMeter.Gateway/Pricing/pricing.json) under `perplexity`, checked on
17 December 2026 against these pages:

- Token prices per model: <https://docs.perplexity.ai/docs/agent-api/models>
- Tool fees: <https://docs.perplexity.ai/getting-started/pricing>
- What each effort level runs: <https://docs.perplexity.ai/docs/agent-api/effort>

One request is a run: the model may search, fetch pages and run code over several steps. The response states the
totals of the run in `usage`, and the gateway prices them:

```
fresh input × input rate + cache reads × cache rate + cache writes × write rate + output × output rate   (per million)
+ web searches × $2.50 or $1.00 per 1,000 (standard or fast)
+ fetch_url × $0.50, image_search × $2.50, people_search and finance_search × $5 per 1,000
+ sandbox: $0.03 per started 20-minute block of container time (usage.tool_calls_details.sandbox.duration_ms)
```

- **Model.** The model in the response, which is the one that served the run, also with a fallback chain (`models`).
- **Service tier.** `priority` (alias `fast`) doubles token prices and `flex` halves them, only on models that list
  the tier. The tier comes from `service_tier` in the response. Tool fees do not change.
- **Search type.** Standard and fast searches are both reported as `search_web`. The gateway takes the type from the
  request's `web_search` tool, then from the effort level as documented (`fast`, `low`, `medium` and `xhigh` search
  fast), and otherwise uses the API's default, the standard search. If the run used an effort level the price file
  does not know, searches are counted at the standard rate, the higher one, and the request says so.

### When the cost is unknown

The record says "unknown" instead of a number, and its reservation stays counted against budgets, when:

- the model has no price in the file, for example the Sonar ids, `openai/gpt-6.1-terra` (which the `high` effort level
  runs, but which the models page does not list), or a price that was published only until a date that has passed
  (`google/gemini-3.7-flash` and `google/gemini-3.8-flash` after 31 December 2026);
- the run read more input in total than the limit at which a model's price rises (272,000 tokens for OpenAI models,
  100,000 for Claude Haiku 5.5, 200,000 for Grok). The limit applies to each model call, and the totals do not say how
  the input was split between calls;
- the response reports a tool the file has no price for, or a sandbox without its container time;
- a stream ends without usage, for example after `response.failed`. A Sonar stream is then estimated from its text,
  but a run's searches and sandbox time leave no trace in the text, so a run is not.

A run that stops at `max_output_tokens` ends with `response.incomplete`, which still has usage and is priced.

### Budgets: what is reserved before the call

The gateway cannot know in advance how many steps and tool calls a run will make, so it reserves by a fixed rule:

1. **Model.** The request's `model`; with a fallback chain, the most expensive of the chain; with only an effort level,
   the model or models the effort page lists for it. If any of them has no price, the request has no price and is
   refused outside Development, like any unpriced model.
2. **Steps.** The request's `max_steps`, else the effort level's documented steps, else 1 (the API's default without
   an effort level), and never more than `Proxy__MaxReservedAgentSteps` (default 10). Effort levels allow up to 300
   steps, and reserving all of them would lock a budget for one request.
3. **Tokens.** Every step and the final answer read the estimated input once. Each of them may write
   `Proxy__MaxReservedOutputTokens`, at most the request's `max_output_tokens` in total.
4. **Tools.** Each step calls every enabled tool with a per-call fee once: the tools the request lists, plus those of
   its effort level (all priced tools for `ultra`, whose tools are not documented). A sandbox or browser counts one
   block. Custom functions and MCP servers have no fee.
5. **Tier.** The request's `service_tier`, else the effort level's (`fast` runs at `priority`), where the model offers it.

This is a rule, not a bound. A run can make several tool calls per step or read a long conversation through
`previous_response_id`, which the gateway does not see. As with every provider, the reservation is replaced by the
real cost when the run ends, and the last request admitted can overshoot a budget.

A request with a saved `profile` is not priced before the call: its model and tools are not in the request.

### The cost Perplexity states

Responses contain `usage.cost.total_cost`. The gateway stores it next to its own calculation and adds a note when the
two differ by more than 1%. It never counts as the cost: Perplexity calls it an estimate, budgets need a price before
the call, and the gateway keeps one rule for every provider, prices from a file with a source.

## Sonar Chat Completions

Perplexity ended support for Sonar Chat Completions on 27 September 2026. Synchronous and streaming requests "keep
working: they are being reformulated as Agent API requests", rolled out model by model
([source](https://docs.perplexity.ai/docs/agent-api/migrate-from-sonar/overview)). The pricing page lists no Sonar model
and no request fees by search context size, and what a reformulated request costs is not documented.

**So `pricing.json` has no price for the Sonar ids** (`sonar`, `sonar-pro`, `sonar-reasoning-pro`,
`sonar-deep-research`). Outside Development they are refused with `unpriced_model`. Migrate to the Agent API: the
migration guide maps `sonar` and `sonar-pro` to the `fast` effort level, `sonar-reasoning-pro` to `low` and
`sonar-deep-research` to `high`. The Agent API model `perplexity/sonar` has a published price.

If you have a Sonar price you trust, add the model under `perplexity` with `requestFeePerThousand` by context size:

```json
{
  "id": "sonar-pro",
  "requestFeePerThousand": { "low": 6, "medium": 10, "high": 14 },
  "tiers": { "standard": { "rates": { "input": 3, "output": 15 } } }
}
```

These numbers are only an example of the format. The fee follows `usage.search_context_size`, else the request's
`web_search_options.search_context_size`, else the model's `defaultSearchContext` if you set one; otherwise the cost
is unknown. Responses that report `citation_tokens`, `num_search_queries` or `reasoning_tokens` have an unknown cost,
because these units have no price in the file.
