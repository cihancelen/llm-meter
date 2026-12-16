# Security

## Reporting a problem

Please do not open a public issue. Use **Report a vulnerability** on the repository's Security tab (GitHub's private
vulnerability reporting). You will get an answer within a week. Fixes are released as a new version and described
in [CHANGELOG.md](CHANGELOG.md) once users can update.

## Supported versions

LLM Meter is before 1.0. Only the latest release gets security fixes.

## What the gateway protects, and how

The gateway holds provider keys and sees every prompt and answer that passes through it. It is built so that a
default installation keeps as little of that as possible.

| Asset | Protection |
|---|---|
| Provider keys and Google credentials | Read only from configuration and sent only to the configured provider URL. Never stored in the database, never returned by the API, never logged: the HTTP client's own logging is removed, because at Trace level it prints headers. A provider's 401 message is not passed to the client, since it can quote parts of the key. |
| Prompts and answers | Passed through as bytes. Only token counts, the model name and a few labels (user id, feature) are stored. Answer text is measured for its length and dropped. Nothing logs bodies. Tests check that keys and prompt text appear neither in the database nor in the logs. |
| Gateway keys | 256 random bits each, stored as SHA-256 hashes. Shown once at creation. |
| Admin key | Compared in constant time. After 10 wrong keys within 5 minutes, admin requests from that address are refused with 429 until the window ends. At least 16 characters; create one with `openssl rand -hex 24`. The development key is refused outside Development. |
| Dashboard | Served with a strict Content-Security-Policy. The admin key travels in a header, not a cookie, so other sites cannot use a signed-in browser (no CSRF). It is kept in session storage until the tab closes. |
| Network exposure | `dotnet run` and the Compose files listen on 127.0.0.1 only. The container listens on port 8080 on all of its interfaces, as containers must; publish it on loopback or behind a reverse proxy with HTTPS. |

**Webhooks and SSRF.** The budget alert webhook URL is set only in configuration (`Alerts__WebhookUrl`), not through
the admin API, so whoever can set it can already change the provider URLs and keys. It must be HTTPS outside
Development. Redirects are not followed, the answer is never read or shown, and the URL is never logged (only its
host), because chat webhooks carry a secret token in the path.

**CSV export.** User ids, features and model names come from clients. Values that a spreadsheet would run as a
formula are prefixed with an apostrophe.

## In scope

- Leaks of provider keys, gateway keys, the admin key, prompts or answers through the API, logs, database or errors.
- Ways to send a request to a provider without it being metered, or to spend under another app's budget.
- Bypassing the admin key, or the Vertex AI project restriction.
- Requests that make the gateway contact hosts other than the configured providers and webhook.

## Out of scope

- Prices that are wrong or out of date. Please report them as an issue with the price form.
- Budgets that are exceeded by the last request admitted; this is documented behaviour (see the README).
- Denial of service by an app that holds a valid gateway key; use the per-app rate limit.
- What providers do with the data they receive. Their terms and data handling remain the operator's responsibility.
