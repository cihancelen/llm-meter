# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
versions follow [Semantic Versioning](https://semver.org/). Before 1.0, a minor version can break things; it says so.

## [Unreleased]

### Added

- Perplexity's Agent API (`/v1/agent`, `/v1/responses`), streamed or not, priced from its published token rates and
  tool fees: web search (standard and fast), fetch_url, image, people and finance search, and sandbox time. Budgets
  reserve a run by a documented rule. See [docs/perplexity.md](docs/perplexity.md).
- Budget alerts: a webhook (`Alerts__WebhookUrl`) is told once per period when spend passes 80% and 100% of a budget.
- CSV export of the requests that match the dashboard filters.
- A warning at startup and in the dashboard when prices were last checked more than 60 days ago.
- Prices that a provider publishes only until a date stop applying after it.
- Several gateways can run against one database behind a load balancer. Budgets, alerts and the admin lockout hold
  for all of them together, the rate limit is shared out between them, and changes to apps reach every instance
  within two seconds. See [docs/several-instances.md](docs/several-instances.md) for what is exact and what is not.
  `scripts/cluster.sh` runs two instances behind nginx to try it.
- `Proxy__WhenBudgetsUnavailable=Allow` forwards requests under a budget while the database cannot be reached,
  instead of refusing them. Their cost is counted once it is back.

### Changed

- The demo traffic uses Perplexity's Agent API instead of Sonar.
- Spend and budget reservations are kept in Postgres instead of in memory. Every metered request now makes one
  round trip to the database before it is forwarded, about 0.6 ms more per request on one machine. Without the
  database, requests that a budget applies to are refused with `503 budget_unavailable`; the others still go through.
  Upgrading carries this month's spend over.
- `Proxy__RequestsPerMinutePerApp` is now divided between the instances that are running.

### Fixed

- Instances that start at the same moment on a new database no longer fail on the migrations.
- The first start on a new database no longer logs an error from EF Core.

### Security

- After 10 wrong admin keys within 5 minutes, admin requests from that address are refused for the rest of the window,
  on every instance.
