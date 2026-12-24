# Running several instances

You can run two or more gateways against one Postgres database behind any load balancer. They share nothing but the
database: no Redis, no shared disk, no direct connection between them. This page says what holds exactly, what is
approximate and by how much, and what stays per instance.

## Try it

```bash
scripts/cluster.sh
```

This starts Postgres, the mock provider and two gateways at the same moment, with nginx in front of them on
<http://localhost:5150> (admin key `local-dev-admin-key`). The response header `X-Upstream` shows which instance
answered. The script needs the .NET SDK and Docker, and pulls the small `nginx:1.29-alpine` image.

In production, give every instance the same configuration and the same version, point them at the same database, and
put them behind your load balancer. Instances that start together take turns with the migrations.

## Settings

| Setting | Default | Meaning |
|---|---|---|
| `Cluster__SyncInterval` | 00:00:02 | How often each instance reports to the others, reloads apps and budgets changed elsewhere, and, if it leads, runs the jobs that must run once |
| `Cluster__InstanceTimeout` | 00:00:15 | After this long without a report an instance counts as gone. At least three times the sync interval |
| `Cluster__PeerSettleWait` | 00:00:00.025 | How long a request waits, once, before it is told that a budget is filled by requests still running, so that one that just finished on another instance is settled first. Only with more than one instance. Zero turns it off |

## What holds across instances

| | How | Guarantee |
|---|---|---|
| **Budgets** | Every admitted request holds its estimate in a row. One database function checks every budget that applies and adds the hold, under a lock per balance that all instances take | The same as with one instance: a request is admitted while spent + reserved is below the limit, so the overshoot is at most the last request admitted plus what the estimates got wrong |
| **Spend** | Counters per app, user and feature, per day and month, in Postgres. A usage record and the spend it adds are written in one transaction | Counted once, also when a write is retried |
| **A crashed instance's requests** | The leader charges its holds at their estimate once it has not reported for the instance timeout | Spend does not disappear. If the instance was only slow and settles later, only the difference to the estimate is added |
| **Alerts** | Only the leader checks, against the spend of all instances. Each alert is claimed by a row before it is sent | At most once per budget, subject, period and threshold. An instance that dies between the claim and the delivery loses that alert |
| **Leadership** | A lease row that the leader renews at every sync. An instance stops acting as leader before its lease can expire | One leader at a time. If it dies, another takes over within the instance timeout plus one sync interval (17 seconds by default); if it stops normally, at the next sync |
| **Admin lockout** | The wrong keys per address are counted in Postgres | Ten wrong keys in five minutes, spread over any number of instances, lock the address out on all of them |
| **New budgets and limits** | The reservation reads them from the database | Apply at once on every instance |
| **Migrations** | An advisory lock around the migration step | Instances that start together on a new or old database apply each migration once |

## What is approximate

| | Bound |
|---|---|
| **Rate limit** (`Proxy__RequestsPerMinutePerApp`) | Each instance allows `ceil(limit / N)` per minute and app, where N is the number of instances that reported within the instance timeout. Together they admit at most N − 1 requests more than the limit. An app that the load balancer sends to fewer instances gets less: through one instance only, `ceil(limit / N)`. When N changes, each instance starts a new window, so for one minute up to about twice the limit can pass. An instance that stopped is still counted for up to the instance timeout |
| **Changes to apps** (new or revoked keys, names, the stream usage setting) | Reach the other instances within one sync interval, 2 seconds by default. A revoked key keeps working on them until then |
| **Finished requests on another instance** | A request's hold that covers its cost is settled by the background writer, normally within milliseconds of the response. A request on another instance that only this hold keeps out waits for that once, for `Cluster__PeerSettleWait`, and is then answered `budget_exceeded` as well. Only if the writer takes longer than the wait is it refused as `budget_reserved` with `x-should-retry: true` and `Retry-After: 2`, and its retry sees the settled spend. A budget that really is filled by running requests is answered after the same wait. On the instance that ran the finished request, the refusal settles it first and answers `budget_exceeded` right away. The dashboard shows such a hold as reserved for those milliseconds |
| **Capacity held by a crashed instance** | Its holds block their share of a budget until the leader charges them, within the instance timeout plus one sync interval |

## What stays per instance

- **Queued usage records.** Each instance writes its own in the background. A killed instance loses those it had not
  written yet; their holds are then charged at their estimate, so budgets stay right, but the requests are missing
  from the reports.
- **The price file.** Each instance prices with its own `pricing.json`. During a rolling update that changes prices,
  instances of the two versions charge different prices for the same request.
- **Shutdown.** Each instance drains its own running requests (`Proxy__ShutdownDrain`).
- **Google access tokens**, and the warning about prices that were checked too long ago, which each instance logs.
- **When Postgres cannot be reached**, each instance decides alone: requests that no budget applies to go through,
  as before, and the others are refused with `503 budget_unavailable` and `x-should-retry: true`, or forwarded
  unchecked if `Proxy__WhenBudgetsUnavailable=Allow`. Wrong admin keys
  are then counted on this instance only.

## Cost

Every metered request now makes one round trip to Postgres before it is forwarded, and a request that cost more than
its hold makes a second one after its response. Holds that cover the cost are settled in batches by the background
writer.

Measured on one laptop with Postgres in Docker on the same machine and the mock provider, which answers in about
6 ms, with `ab` sending 3,000 sequential requests and 20,000 requests 32 at a time, all for one user with a budget.
Each figure is the mean of three runs, and the overhead is the difference to the same run sent straight to the mock
provider:

| | Budgets in memory, one instance | Budgets in Postgres |
|---|---|---|
| Overhead per sequential request | 0.1 ms | 1.0 ms |
| 32 in parallel, one budget subject | 3,700 requests/s, 1.0 ms overhead | 2,700 requests/s, 4.4 ms overhead |

Requests under the same balance queue on its lock, so the second row is the worst case for one user or one app
budget. With the database on another machine, add its network round trip to every request.
