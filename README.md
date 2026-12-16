# LLM Meter

A self-hosted gateway that sits between your products and the OpenAI and Anthropic APIs. It forwards each call, works out what it cost, and shows the spend per user, feature and model. Budgets stop a user, a feature or a whole app once a limit is reached.

![Overview with demo data](docs/overview.png)

*Demo data from the traffic generator. One invented user causes most of the spend, and a budget of $1 per day stops them.*

## Quick start

You need the .NET 10 SDK, Node 22 with pnpm 10, and Docker. The steps below use a mock provider, so they cost nothing.

```bash
docker compose up -d --wait                         # Postgres on 5142
pnpm --dir dashboard install
pnpm --dir dashboard build                          # the gateway serves the result

dotnet run --project src/LlmMeter.MockUpstream      # terminal 1, port 5143
dotnet run --project src/LlmMeter.Gateway           # terminal 2, port 5140
dotnet run --project src/LlmMeter.DemoTraffic       # terminal 3, sends demo traffic and exits
```

Open <http://localhost:5140> and sign in with `local-dev-admin-key`. The gateway accepts this key only in the Development environment.

To work on the dashboard, run `pnpm --dir dashboard dev` and open <http://localhost:5141>.

Run the tests with `dotnet test` (needs Docker) and `pnpm --dir dashboard test`.

## Use it with real providers

Publish the gateway and configure it through the environment:

```bash
pnpm --dir dashboard build
dotnet publish src/LlmMeter.Gateway -c Release -o out

export ConnectionStrings__Postgres='Host=...;Database=...;Username=...;Password=...'
export Admin__Key='at least 16 characters'
export Proxy__Providers__OpenAI__ApiKey='...'
export Proxy__Providers__Anthropic__ApiKey='...'
export Proxy__Providers__Zai__ApiKey='...'
cd out && dotnet LlmMeter.Gateway.dll
```

Put it behind HTTPS, because gateway keys and the admin key travel in headers. The gateway applies database migrations when it starts.

Add an app in the dashboard to get a gateway key. In the product, change the base URL and the key:

```ts
const openai = new OpenAI({ baseURL: 'https://meter.example.com/openai/v1', apiKey: process.env.METER_KEY })
const zai = new OpenAI({ baseURL: 'https://meter.example.com/zai/api/paas/v4', apiKey: process.env.METER_KEY })
const anthropic = new Anthropic({ baseURL: 'https://meter.example.com/anthropic', apiKey: process.env.METER_KEY })

await anthropic.messages.create(
  { model, max_tokens, messages },
  { headers: { 'X-Meter-User': user.id, 'X-Meter-Feature': 'chapter-writer' } },
)
```

The two headers are optional, and calls without them show up as "not attributed". Use an internal id for the user, not an email address, because the value is stored.

| Forwarded and metered | Forwarded, free | Refused |
|---|---|---|
| OpenAI Chat Completions, Responses and Embeddings, Anthropic Messages, Z.ai Chat Completions | Model lists, Anthropic token counting | Everything else, for example images, audio, batches and background responses |

Other endpoints are refused because they would cost money without being counted.

> **Changed default:** outside Development, the gateway now refuses models that are not in [`pricing.json`](src/LlmMeter.Gateway/Pricing/pricing.json). It used to forward them without a cost. Add the model to the file, or set `Proxy__RejectUnpricedModels=false` to get the old behaviour back.

| Setting | Default | Meaning |
|---|---|---|
| `Proxy__RequestsPerMinutePerApp` | 600 | Rate limit for each app |
| `Proxy__RejectUnpricedModels` | true, but false in Development | Refuse models that have no known price |
| `Proxy__MaxReservedOutputTokens` | 2000 | Most output tokens a running request reserves in a budget |
| `Proxy__UpstreamIdleTimeout` | 00:10:00 | How long a provider may stay silent |
| `Proxy__ShutdownDrain` | 00:00:20 | How long running responses may continue during shutdown |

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

**Cost.** Token counts come from the provider's own response. Prices live in [`pricing.json`](src/LlmMeter.Gateway/Pricing/pricing.json) with their source and the date they were checked. Each record keeps the prices it was calculated with, so a later price change does not alter history.

**Missing numbers are never shown as zero.** If a response breaks off, its usage is estimated and marked as such. If a model has no known price, the request is listed without a cost and counted next to the total.

**Budgets.** Before a call, the gateway reserves its estimated cost, then replaces the reservation with the real cost. A request is admitted while spent plus reserved is below the limit.

**Privacy.** Prompts and completions are never stored or logged. Provider keys come only from the configuration, and only hashes of gateway keys are stored.

### Why not YARP?

[YARP](https://github.com/dotnet/yarp) is the usual choice for a reverse proxy in .NET. It brings routing, load balancing and health checks, and it handles the details of HTTP forwarding. This gateway has two fixed targets and uses none of the first three. It must also read the request body to find the model, and look at each response chunk while copying it. That copy loop is the product, so it is written out with `HttpClient` in [`MeteredProxy.cs`](src/LlmMeter.Gateway/Proxy/MeteredProxy.cs). YARP would be the better choice with many targets or with WebSockets.

### One change to your requests

OpenAI reports usage for streamed chat completions only if the request asks for it. The gateway therefore adds `stream_options.include_usage` when the client has not set it. The client then receives one extra chunk with an empty `choices` list. If a client cannot handle that, turn it off for the app, and its streamed costs are estimated.

## What you can learn here

| Topic | Where |
|---|---|
| Forwarding a stream without buffering, and handling disconnects | [`MeteredProxy.cs`](src/LlmMeter.Gateway/Proxy/MeteredProxy.cs) |
| Parsing server-sent events that are split anywhere, even inside a character | [`SseEventSplitter.cs`](src/LlmMeter.Gateway/Usage/SseEventSplitter.cs) and its [tests](tests/LlmMeter.Tests/Usage/SseEventSplitterTests.cs) |
| Keeping a limit under concurrency with reservations and one lock | [`BudgetLedger.cs`](src/LlmMeter.Gateway/Budgets/BudgetLedger.cs) |
| A background queue with `Channel<T>` and `BackgroundService` that is emptied on shutdown | [`UsageRecorder.cs`](src/LlmMeter.Gateway/Usage/UsageRecorder.cs) |
| Calculating money with `decimal` from a data file | [`PriceBook.cs`](src/LlmMeter.Gateway/Pricing/PriceBook.cs) |
| Custom authentication handlers in ASP.NET Core | [`Security/`](src/LlmMeter.Gateway/Security) |
| Minimal APIs with typed results, and grouping in SQL through EF Core | [`ReportEndpoints.cs`](src/LlmMeter.Gateway/Reports/ReportEndpoints.cs) |
| Integration tests with a real Postgres and a fake provider | [`Integration/`](tests/LlmMeter.Tests/Integration) |

A good order for reading is `Program.cs`, then `MeteredProxy.cs`, then `BudgetLedger.cs`.

## Limitations

- **Budgets can be exceeded a little.** The last request admitted may cost more than is left, and an estimate can be too low. With a limit of $0.01, a single $0.40 request still goes through, and the next one is stopped.
- **Run one instance only.** Budgets and rate limits are kept in memory. Spend is rebuilt from Postgres after a restart.
- **A crash loses queued records.** A normal shutdown writes them all if the database is reachable. A killed process does not.
- **Models without a price escape budgets if you allow them.** They are refused by default outside Development, and listed as having no price where they are allowed.
- **Estimates are rough.** They come from the size of the text, so hidden reasoning tokens of an interrupted response are missed.
- **Some charges are not metered.** These are fees for OpenAI's hosted tools and surcharges for OpenAI's regional processing. Negotiated discounts and Anthropic's priority tier are counted at list price.
- **Prices are maintained by hand.** Compare the totals with your provider's invoice from time to time.
- **It has only been tested against the mock provider.** The mock follows the official API documentation, but no real provider was called.
- **There is one admin key.** It is kept in the browser's session storage until the tab is closed. Requests refused by the rate limit are not recorded.

## Roadmap

- Gemini
- Several gateway instances, with budgets in Redis
- Falling back to another model or provider
- Semantic cache
- Alerts for unusual spending
- Prompt versions
- Several organisations with their own accounts

## License

[MIT](LICENSE)
