# Contributing

Thanks for helping. The most useful contribution is often the smallest: **a price that is wrong or out of date.**
Providers change prices without notice, and a meter is only as good as its prices.

## Updating prices

Prices live in [`src/LlmMeter.Gateway/Pricing/pricing.json`](src/LlmMeter.Gateway/Pricing/pricing.json), in USD per
million tokens, exactly as the providers publish them.

1. **Use the provider's own page only.** Not a blog, an aggregator, another gateway's price list or client code. The
   current sources are the `sourceUrl` of each provider in the file. If a price is not on an official page, leave
   the model out: an unpriced model is refused or shown as "unknown cost", which is better than a guessed one.
2. **Change the numbers, then `checkedOn`** (the day you compared the whole provider section with the page, in UTC),
   and the file's `version` (`YYYY-MM-DD.n`).
3. **Announced changes** go into `scheduled` with their `from` date, so they apply on time even if nobody updates the
   file that day. A price published only until a date gets a `scheduled` entry with empty `tiers` from the day after.
4. **Run the price tests:** `dotnet test -- --filter-namespace "*Pricing*"`. If you add a model with an unusual rule
   (a long-context limit, a tier, a fee per call), add a test with numbers you worked out by hand.
5. **Open a pull request** with the link to the page and, if it helps, the relevant lines of the page quoted.

You can also report a price without changing code: open an issue with the "Price is wrong or missing" form.

Model ids are the ones the provider's API returns. Dated snapshots (`gpt-4.1-2025-04-14`) are matched to their
model automatically; anything else that differs, such as a fine-tune, is not.

The gateway warns at startup, and the dashboard shows a banner, when a provider's `checkedOn` is older than 60 days
(`Pricing__MaxAgeDays`). A weekly workflow fails for the same reason, so maintainers notice too.

## Setup

You need the .NET 10 SDK, Node 22 with pnpm 10, and Docker. Python 3.13 or later only for `evals/`.

```bash
scripts/dev.sh --demo          # Postgres, mock provider, gateway, dashboard and demo traffic
scripts/cluster.sh             # two gateways behind a load balancer
dotnet test                    # unit and integration tests; Testcontainers starts its own Postgres
pnpm --dir dashboard test
```

The end-to-end tests run the official SDKs and a browser against the gateway; see the README. No test calls a real
provider, and none may: the mock in `src/LlmMeter.MockUpstream` follows the providers' documentation instead.

## Layout

| Path | What |
|---|---|
| `src/LlmMeter.Gateway/Proxy` | Forwarding, budget reservation, the copy loop (`MeteredProxy.cs`) |
| `src/LlmMeter.Gateway/Usage` | One usage reader per API format, fed the same bytes the client gets |
| `src/LlmMeter.Gateway/Pricing` | `pricing.json` and the arithmetic (`PriceBook.cs`) |
| `src/LlmMeter.Gateway/Budgets`, `Alerts` | The ledger in Postgres, budget endpoints, webhook alerts |
| `src/LlmMeter.Gateway/Cluster` | Instances reporting to each other, the leader lease, reloading changes |
| `src/LlmMeter.Gateway/Reports` | Dashboard API and CSV export |
| `src/LlmMeter.MockUpstream` | A fake provider that answers like the real ones, and misbehaves on request |
| `src/LlmMeter.DemoTraffic` | Invented traffic for the dashboard |
| `dashboard/` | React dashboard, built into the gateway's `wwwroot` |
| `tests/LlmMeter.Tests` | xUnit tests; `Integration/` runs a real gateway against Postgres and the mock |
| `tests/e2e` | Playwright: official SDKs and the dashboard in a browser |
| `evals/` | Python tool that compares models through the gateway |

## Adding a provider endpoint

1. Add a `MeteredApi` in `Proxy/MeteredApi.cs` and map it in `Proxy/ProxyEndpoints.cs`. Unlisted paths stay refused.
2. Write a `UsageReader` for its response format, streamed and not, with tests that split the stream at every byte
   (see `Usage/UsageReaderTests.cs`).
3. Teach the mock the format, from the official documentation, and add integration tests that compare the bytes the
   client gets with what the mock sent.
4. Add its prices with a source, as above.

## Style

- Commits follow Conventional Commits in the imperative, with a scope when it helps: `feat(pricing): ...`,
  `fix(proxy): ...`, `docs: ...`. One change per commit, with its tests.
- Warnings are errors, and the analyzers are on. `dotnet format` and the `.editorconfig` decide formatting.
- Comments say why, not what. Documentation is short and specific.
- Money is `decimal`. A missing number is `null` and shown as unknown, never `0`.
- Never log, store or return prompts, answers or keys. Add a test if you touch that area.
