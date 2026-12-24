# LLM Meter

A self-hosted gateway that sits between your products and the APIs of OpenAI, Anthropic, Z.ai, Perplexity and Google (Gemini on Vertex AI). It forwards each call, works out what it cost, and shows the spend per user, feature, model and provider. Budgets stop a user, a feature or a whole app once a limit is reached.

**Status: before 1.0.** It works and is tested, but has only been run against a mock provider that follows the official documentation, not against the real APIs. Expect changes between minor versions; [CHANGELOG.md](CHANGELOG.md) lists them.

![Overview with demo data](docs/overview.png)

*Demo data from the traffic generator. One invented user causes most of the spend, and a budget of $1 per day stops them. The banner appears because two requests used a model without a price.*

## Quick start

You need the .NET 10 SDK, Node 22 with pnpm 10, and Docker. Everything below uses a mock provider, so it costs nothing.

```bash
scripts/dev.sh --demo
```

This starts Postgres, the mock provider, the gateway and the dashboard, and sends demo traffic. Open <http://localhost:5141> and sign in with `local-dev-admin-key`. The gateway accepts this key only in the Development environment. Ctrl+C stops everything except Postgres.

To start the parts one by one instead:

```bash
docker compose up -d --wait                         # Postgres on 5142
pnpm --dir dashboard install
pnpm --dir dashboard build                          # the gateway serves the result

dotnet run --project src/LlmMeter.MockUpstream      # terminal 1, port 5143
dotnet run --project src/LlmMeter.Gateway           # terminal 2, http://localhost:5140
dotnet run --project src/LlmMeter.DemoTraffic       # terminal 3, sends demo traffic and exits
```

If a port is taken, copy `.env.example` to `.env` and change it there. Docker Compose and `scripts/dev.sh` read that file, but `dotnet run` does not.

### Tests

```bash
dotnet test                                         # unit and integration tests, needs Docker
pnpm --dir dashboard test

# The official SDKs and a browser against the gateway and the mock provider.
# Needs Postgres, the built dashboard, and free ports 5140 and 5143.
docker compose up -d --wait
pnpm --dir dashboard install && pnpm --dir dashboard build
pnpm --dir tests/e2e install
pnpm --dir tests/e2e exec playwright install chromium
pnpm --dir tests/e2e test
```

## Use it with real providers

The Compose profile `full` runs the gateway in a container next to Postgres. Set at least `METER_ADMIN_KEY` and one provider in `.env`:

```bash
cp .env.example .env
docker compose --profile full up -d --build         # http://localhost:5140
```

To try the same setup without real providers, use the mock. The admin key is then `mock-stack-admin-key`, unless you set one.

```bash
docker compose -f compose.yaml -f compose.mock.yaml --profile full up -d --build
```

Without Docker, publish the gateway and configure it through the environment:

```bash
pnpm --dir dashboard install && pnpm --dir dashboard build
dotnet publish src/LlmMeter.Gateway -c Release -o out

export ConnectionStrings__Postgres='Host=...;Database=...;Username=...;Password=...'
export Admin__Key='at least 16 characters'
export Proxy__Providers__OpenAI__ApiKey='...'
export Proxy__Providers__Anthropic__ApiKey='...'
export Proxy__Providers__Zai__ApiKey='...'
export Proxy__Providers__Perplexity__ApiKey='...'
export Proxy__Google__Project='my-project'
cd out && dotnet LlmMeter.Gateway.dll
```

Outside Development, the gateway refuses to start without an admin key or with the public development key. `/healthz` tells you that the process is alive, and `/readyz` that it also reaches Postgres. Without Postgres, requests that a budget applies to are refused with `503 budget_unavailable`, and the others still go through.

You can run several instances against one database behind a load balancer. [docs/several-instances.md](docs/several-instances.md) says what then holds exactly, what is approximate and by how much, and what stays per instance.

Put it behind HTTPS, because gateway keys and the admin key travel in headers. The Compose file publishes the gateway on 127.0.0.1 only; if you run the image yourself, do not publish port 8080 on a public interface without a reverse proxy in front. The gateway applies database migrations when it starts.

Add an app in the dashboard to get a gateway key. In the product, change the base URL and the key:

```ts
const openai = new OpenAI({ baseURL: 'https://meter.example.com/openai/v1', apiKey: process.env.METER_KEY })
const zai = new OpenAI({ baseURL: 'https://meter.example.com/zai/api/paas/v4', apiKey: process.env.METER_KEY })
const perplexity = new Perplexity({ baseURL: 'https://meter.example.com/perplexity', apiKey: process.env.METER_KEY })
const google = new GoogleGenAI({
  vertexai: true,
  apiKey: process.env.METER_KEY,
  httpOptions: { baseUrl: 'https://meter.example.com/google' },
})
const anthropic = new Anthropic({ baseURL: 'https://meter.example.com/anthropic', apiKey: process.env.METER_KEY })

await anthropic.messages.create(
  { model, max_tokens, messages },
  { headers: { 'X-Meter-User': user.id, 'X-Meter-Feature': 'chapter-writer' } },
)
```

The two headers are optional, and calls without them show up as "not attributed". Use an internal id for the user, not an email address, because the value is stored.

**Your responsibility.** LLM Meter forwards your requests to the providers with your keys. The providers' terms, their data handling and retention, and what you may send them remain your responsibility as the operator, as does telling your users that a gateway and these providers process their requests. LLM Meter itself stores no prompts or answers; see [SECURITY.md](SECURITY.md).

| Provider | Forwarded and metered | Forwarded, free |
|---|---|---|
| OpenAI | Chat Completions, Responses, Embeddings; Moderations, recorded at $0 because [OpenAI does not charge for them](https://developers.openai.com/api/docs/guides/moderation) | Model list |
| Anthropic | Messages | Model list, token counting |
| Z.ai | Chat Completions | |
| Perplexity | Agent API (`/v1/agent`, `/v1/responses`) with its tool fees; Sonar Chat Completions (`/chat/completions`, `/v1/sonar`), which has no published price. See [docs/perplexity.md](docs/perplexity.md) | |
| Google | `generateContent`, `streamGenerateContent` for Gemini on Vertex AI | `countTokens` |

Everything else is refused, for example images, batches and background responses, because it would cost money without being counted.

> **Changed default:** outside Development, the gateway now refuses models that are not in [`pricing.json`](src/LlmMeter.Gateway/Pricing/pricing.json). It used to forward them without a cost. Add the model to the file, or set `Proxy__RejectUnpricedModels=false` to get the old behaviour back.

### Gemini on Vertex AI

Vertex AI does not use a fixed API key. The gateway gets short-lived tokens through [Application Default Credentials](https://cloud.google.com/docs/authentication/application-default-credentials) and renews them itself. On Google Cloud, that is the service account of the machine. Elsewhere, point `GOOGLE_APPLICATION_CREDENTIALS` (in Compose, `METER_GOOGLE_CREDENTIALS_FILE`) to a credentials file. Give the account only the role `roles/aiplatform.user`.

Your products never see these credentials, and they cannot choose the project or location. Those come only from the gateway's configuration. A request that names another project, in the URL or in a field such as `cachedContent`, is refused.

Some details of Google's JavaScript SDK matter here:

- `vertexai: true` is required. Without it, the SDK calls the Gemini Developer API, which has other paths and prices, and the gateway answers 404.
- Pass the gateway key as `apiKey` and leave out `project` and `location`. Without an `apiKey`, the SDK looks for Google credentials on the client.
- Both `generateContent` and chats work. Features with their own endpoints, such as embeddings, files and live sessions, do not.

### Settings

| Setting | Default | Meaning |
|---|---|---|
| `Proxy__Google__Project` | none | Google Cloud project for Gemini, which is off without one |
| `Proxy__Google__Location` | global | `global`, `us`, `eu` or a region |
| `Proxy__RequestsPerMinutePerApp` | 600 | Rate limit for each app, shared out between the instances |
| `Proxy__RejectUnpricedModels` | true, but false in Development | Refuse models that have no known price |
| `Proxy__WhenBudgetsUnavailable` | Refuse | What happens to requests under a budget while Postgres cannot be reached: `Refuse` answers `503 budget_unavailable`, `Allow` forwards them unchecked and counts their cost once the database is back, so budgets can be overspent during the outage |
| `Proxy__MaxReservedOutputTokens` | 2000 | Most output tokens a running request reserves in a budget, per model call for agent runs |
| `Proxy__MaxReservedAgentSteps` | 10 | Most steps of a Perplexity Agent API run that its budget reservation counts |
| `Proxy__UpstreamIdleTimeout` | 00:10:00 | How long a provider may stay silent |
| `Alerts__WebhookUrl` | none | Gets a JSON POST when spend under a budget passes a threshold, once per budget, subject and period. HTTPS only outside Development |
| `Alerts__Thresholds__0`, `__1`... | 80, 100 | Percentages of each budget's limit |
| `Alerts__Secret` | none | Signs alert bodies with HMAC-SHA256 in `X-Meter-Signature: sha256=...` |
| `Pricing__MaxAgeDays` | 60 | Warn at startup and in the dashboard when a provider's prices were checked longer ago. 0 turns it off |
| `Cluster__SyncInterval`, `Cluster__InstanceTimeout` | 00:00:02, 00:00:15 | How often instances report to each other, and when one counts as gone; see [docs/several-instances.md](docs/several-instances.md) |
| `Proxy__ShutdownDrain` | 00:05:00 | How long running responses may continue during shutdown. Long enough for a slow non-streaming completion, which has an unknown cost if it is cut off. The host waits 25 seconds more for the usage records, so give your orchestrator at least the sum (Compose: `stop_grace_period`) |

### Alerts and exports

A budget alert is a JSON POST with a `text` field that chat tools such as Slack's incoming webhooks show as a message, and the details beside it (`appName`, `scope`, `subject`, `period`, `limitUsd`, `spentUsd`, `thresholdPercent`, `resetsAt`). Spend is checked every 30 seconds, by one instance if you run several. If spend jumps past two thresholds at once, only the higher one is sent. An alert that fails three times is logged and not retried.

**Export CSV** on the Requests page downloads every request that matches the filters, with tokens, cost and status. Unknown costs are empty, not zero, so a spreadsheet sum does not treat them as free.

## Compare models before switching

[`evals/`](evals/README.md) is a small Python tool that runs your own cases against several models through the gateway.
It puts quality, cost and latency side by side, stops at a hard cost limit, and says so when there is not enough evidence.

## How it works

```
 product ──► gateway key ──► rate limit ──► budget: reserve ──► provider
    ▲                                                              │
    └──────────── each chunk, unchanged, as it arrives ◄───────────┤
                                                                   ▼ copy
                                                             read the usage
                                                                   │
                  Postgres ◄── background writer ◄── queue ◄── price it, settle the budget
                     │
                     └──► reports API ──► dashboard (admin key)
```

**Cost.** Token counts come from the provider's own response. Prices live in [`pricing.json`](src/LlmMeter.Gateway/Pricing/pricing.json) with their source and the date they were checked. Announced price changes are in the file too and apply from their date. Each record keeps the prices it was calculated with, so a later price change does not alter history. Perplexity's Agent API adds fees per tool call and for sandbox time; they are part of the reservation before the call and of the cost after it. When a provider states its own cost (Perplexity does), it is stored next to the calculated one for comparison but never used, because budgets need a price before the call.

**Missing numbers are never shown as zero.** If a response breaks off, its usage is estimated and marked as such. If a cost is unknown, because the model has no price or no usage came back, a banner on every page says how many requests are missing from the total.

**Budgets.** Before a call, the gateway reserves its estimated cost, then replaces the reservation with the real cost. A request is admitted while spent plus reserved is below the limit. Spend and reservations live in Postgres and are checked in one database function, so the limit holds for all instances together.

**Privacy.** Prompts and completions are never stored or logged. Provider keys come only from the configuration, and only hashes of gateway keys are stored.

### Why not YARP?

[YARP](https://github.com/dotnet/yarp) is the usual choice for a reverse proxy in .NET. It brings routing, load balancing and health checks, and it handles the details of HTTP forwarding. This gateway has five fixed targets and uses none of the first three. It must also read the request body to find the model, and look at each response chunk while copying it. That copy loop is the product, so it is written out with `HttpClient` in [`MeteredProxy.cs`](src/LlmMeter.Gateway/Proxy/MeteredProxy.cs). YARP would be the better choice with many targets or with WebSockets.

### One change to your requests

OpenAI reports usage for streamed chat completions only if the request asks for it. The gateway therefore adds `stream_options.include_usage` when the client has not set it. The client then receives one extra chunk with an empty `choices` list. If a client cannot handle that, turn it off for the app, and its streamed costs are estimated.

## What you can learn here

| Topic | Where |
|---|---|
| Forwarding a stream without buffering, and handling disconnects | [`MeteredProxy.cs`](src/LlmMeter.Gateway/Proxy/MeteredProxy.cs) |
| Parsing server-sent events that are split anywhere, even inside a character | [`SseEventSplitter.cs`](src/LlmMeter.Gateway/Usage/SseEventSplitter.cs) and its [tests](tests/LlmMeter.Tests/Usage/SseEventSplitterTests.cs) |
| Keeping a limit under concurrency, across processes, with reservations and one lock in Postgres | [`BudgetLedger.cs`](src/LlmMeter.Gateway/Budgets/BudgetLedger.cs) and the [`SeveralInstances`](src/LlmMeter.Gateway/Data/Migrations/20261222140150_SeveralInstances.cs) migration |
| Electing a leader with a lease that expires when its holder dies | [`ClusterService.cs`](src/LlmMeter.Gateway/Cluster/ClusterService.cs) |
| A background queue with `Channel<T>` and `BackgroundService` that is emptied on shutdown | [`UsageRecorder.cs`](src/LlmMeter.Gateway/Usage/UsageRecorder.cs) |
| Calculating money with `decimal` from a data file | [`PriceBook.cs`](src/LlmMeter.Gateway/Pricing/PriceBook.cs) |
| Getting and renewing cloud credentials behind an interface that tests can replace | [`GoogleTokens.cs`](src/LlmMeter.Gateway/Vertex/GoogleTokens.cs) |
| Custom authentication handlers in ASP.NET Core | [`Security/`](src/LlmMeter.Gateway/Security) |
| Minimal APIs with typed results, and grouping in SQL through EF Core | [`ReportEndpoints.cs`](src/LlmMeter.Gateway/Reports/ReportEndpoints.cs) |
| Integration tests with a real Postgres and a fake provider | [`Integration/`](tests/LlmMeter.Tests/Integration) |
| Testing a server with the clients people really use | [`tests/e2e/sdk`](tests/e2e/sdk) |
| A small .NET image with a Node build stage and layer caching | [`Dockerfile`](Dockerfile) |

A good order for reading is `Program.cs`, then `MeteredProxy.cs`, then `BudgetLedger.cs`.

## Limitations

- **Budgets can be exceeded a little.** The last request admitted may cost more than is left, and an estimate can be too low. With a limit of $0.01, a single $0.40 request still goes through, and the next one is stopped.
- **Several instances share budgets exactly, but not everything.** The rate limit is shared out by the number of instances, so it is approximate; a revoked key works on other instances for up to two seconds; and each instance keeps its own queue of usage records. See [docs/several-instances.md](docs/several-instances.md).
- **Budgets need the database.** Every metered request makes one round trip to Postgres before it is forwarded, about 0.6 ms on one machine. Without Postgres, requests that a budget applies to are refused.
- **A crash loses queued records.** A normal shutdown writes them all if the database is reachable. A killed process does not; the budgets then count those requests at their estimate.
- **Models without a price escape budgets if you allow them.** They are refused by default outside Development, and listed as having no price where they are allowed.
- **Estimates are rough.** They come from the size of the text, so hidden reasoning tokens of an interrupted response are missed.
- **Some charges are not metered.** These are fees for OpenAI's hosted tools, surcharges for OpenAI's regional processing, and the storage of Gemini context caches. For Gemini, writes to a cache have their own price on some models from 12 January 2027, but the response does not report them. Negotiated discounts and Anthropic's priority tier are counted at list price.
- **Perplexity's Sonar models have no price.** Perplexity ended support for Sonar Chat Completions on 27 September 2026 and no longer publishes their prices, so they are refused outside Development until you add a price you trust. Use the Agent API instead.
- **Agent runs are reserved by a rule, not a bound.** A Perplexity Agent API run chooses its own steps and tool calls. The reservation counts at most 10 steps with one call of each enabled tool per step, and the `high` effort level is refused outside Development because its model has no published price. See [docs/perplexity.md](docs/perplexity.md).
- **Some requests have no known cost even with a known model.** Examples are audio on models that price it separately, web search on Z.ai, and grounding on Gemini 2.5. The dashboard points them out.
- **Grounded Gemini requests look too expensive at first.** Google gives 5,000 free searches per month, which the gateway does not subtract.
- **Prices are maintained by hand.** Compare the totals with your provider's invoice from time to time.
- **It has only been tested against the mock provider.** The mock follows the official API documentation, but no real provider was called.
- **There is one admin key.** It is kept in the browser's session storage until the tab is closed. Ten wrong keys lock the address out for five minutes; behind a reverse proxy, that address is the proxy's. Requests refused by the rate limit are not recorded.

## When not to use it

- **You need routing, fallbacks, caching or guardrails.** LLM Meter only forwards and meters. Use a full gateway.
- **You need traces, prompt management or evaluations of production traffic.** Use an observability tool; it complements a meter.
- **You run many tenants.** There is one admin key for all of them.
- **You use providers or endpoints it does not know.** Everything it cannot meter is refused.

## Alternatives

Checked in December 2026. All of these are larger projects; pick them when their strengths matter more than a small, auditable meter that you run yourself.

| | What it is | Budgets that stop requests | Better choice when |
|---|---|---|---|
| [LiteLLM](https://github.com/BerriAI/litellm) | Python SDK and proxy for 100+ providers; MIT, with paid enterprise parts | Per key, user, team, end user, tag and model | You need many providers, routing, fallbacks and an established ecosystem |
| [Portkey](https://github.com/Portkey-AI/gateway) | AI gateway with routing, guardrails and observability; MIT gateway, now part of Palo Alto Networks | USD limits on virtual keys | You need enterprise security and governance features |
| [Helicone](https://github.com/Helicone/helicone) | Observability platform and gateway; Apache-2.0, self-hostable | Cost-based rate limits by user or property | You already use it; its maintenance status changed in 2026, so check it first |
| [Langfuse](https://github.com/langfuse/langfuse) | Tracing, evaluations, prompt management and cost analytics, plus an AI gateway in public beta; MIT core | Per [gateway key, user and organisation](https://langfuse.com/docs/gateway/features/budgets) (beta) | You want to understand and improve your LLM calls, not only limit them |
| [OpenRouter](https://openrouter.ai) | Hosted marketplace: one API and key for hundreds of models | Credit limits per key | You want many models without running anything, and accept its fee and a third party in the data path |
| [Vercel AI Gateway](https://vercel.com/docs/ai-gateway) | Hosted gateway with fallbacks and bring-your-own-key | Team, project, key and member budgets | You already deploy on Vercel or use the AI SDK |

What LLM Meter focuses on: budgets per end user and per feature, set by two headers (LiteLLM can do similar with end users and tags); a reservation before each call, so parallel requests cannot all slip past a limit; prices from a file with a source and a date, with unknown costs shown as unknown; no prompt storage; one or more .NET processes and Postgres, nothing else.

## Roadmap

- Falling back to another model or provider
- Semantic cache
- Alerts for unusual spending, beyond fixed thresholds
- Prompt versions
- Several organisations with their own accounts

## Contributing

Prices go out of date faster than code, and a correction with a link to the provider's page is the most valuable contribution. See [CONTRIBUTING.md](CONTRIBUTING.md) for that and for setting up, tests and project layout. Security problems: [SECURITY.md](SECURITY.md). This project follows the [Contributor Covenant](CODE_OF_CONDUCT.md).

## License

[MIT](LICENSE). Bundled components and their licenses: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
