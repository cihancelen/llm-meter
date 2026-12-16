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

### Changed

- The demo traffic uses Perplexity's Agent API instead of Sonar.

### Security

- After 10 wrong admin keys within 5 minutes, admin requests from that address are refused for the rest of the window.
