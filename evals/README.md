# LLM Meter evals

> If I move this feature to a cheaper model, does quality drop, and how much do I save?

`llm-evals` sends your own test cases to two or more models through the LLM Meter gateway, grades the
answers and shows quality, cost and latency side by side. Its answer is one of three: **quality
holds**, **quality drops** or **not enough evidence**.

![Report of a demo run. It is marked as mock output: the answers are scripted.](docs/report-mock.png)

*Mock output. The answers behind this picture are scripted and say nothing about any real model.*

## Quick start

You need Python 3.13 or newer. There is no account, key or cost involved in this part.

```sh
cd evals
python3 -m venv .venv
.venv/bin/pip install -e '.[dev]'

.venv/bin/llm-evals demo --judge     # scripted answers, inside this process
open runs/demo-*/report.html         # Linux: xdg-open
```

### Through the gateway, with its mock provider

This is the real path, except that the provider is fake. From the root of the repository, with the
.NET 10 SDK and Docker:

```sh
docker compose up -d --wait
dotnet run --project src/LlmMeter.MockUpstream      # terminal 1
dotnet run --project src/LlmMeter.Gateway           # terminal 2
```

In a third terminal, create an app in LLM Meter and run the example suite with its key:

```sh
cd evals
export LLM_METER_KEY=$(curl -s http://localhost:5140/api/apps \
  -H 'Authorization: Bearer local-dev-admin-key' -H 'Content-Type: application/json' \
  -d '{"name":"evals"}' | python3 -c 'import json, sys; print(json.load(sys.stdin)["key"])')

.venv/bin/llm-evals run suites/bug-triage.toml --dry-run
.venv/bin/llm-evals run suites/bug-triage.toml --max-cost 1
```

Every model passes 0% here, and that is correct: the mock provider always says "This answer is
synthetic", which is not a bug triage. What you can check is that calls, costs, budgets and resuming
work. `LLM_METER_URL` changes the address of the gateway (default `http://localhost:5140`).

## Commands

| Command | What it does |
| --- | --- |
| `run SUITE --dry-run` | Shows the number of calls and the highest likely cost. Sends nothing. |
| `run SUITE --max-cost USD` | Runs the suite. Add `--judge`, `--trials N` or `--concurrency N`. |
| `run SUITE --max-cost USD --resume RUN` | Continues a run. Finished calls are not paid for again. |
| `report RUN` | Builds the HTML report of a run again. |
| `compare RUN [RUN] --candidate MODEL` | Compares two models, also from two different runs. |
| `demo` | Shows a report without gateway, key or cost. |

Exit codes: 0 finished, 2 wrong input, 3 stopped early (limit or budget), 130 interrupted.

## Writing a suite

A suite is one TOML file. [`suites/bug-triage.toml`](suites/bug-triage.toml) is a complete example.

```toml
name = "release-notes"
baseline = "claude-sonnet-5-5"   # what you use today
trials = 3                       # how often each case is asked per model
max_output_tokens = 500          # reasoning tokens count too
margin = 0.05                    # the drop you would accept, here 5 percentage points
system = "Answer with the version number only."

[[models]]
id = "claude-sonnet-5-5"         # must be in the gateway's pricing.json
provider = "anthropic"

[[models]]
name = "luna-low"                # optional, to compare one id with different params
id = "gpt-6-luna"
provider = "openai"
params = { reasoning = { effort = "low" } }   # passed to the provider as written

[[cases]]
id = "simple"
input = "We shipped 2.4.1 on Tuesday."
expected = "2.4.1"

[[graders]]                      # for every case. [[cases.graders]] adds one to a single case
type = "exact"
```

| Grader | Passes when | Options |
| --- | --- | --- |
| `exact` | the answer equals `value` | `ignore_case` |
| `contains` | every text in `value` appears | `ignore_case` |
| `regex` | `pattern` matches somewhere | `ignore_case` |
| `numeric` | the only number in the answer is close to `value` | `tolerance`, `relative_tolerance` |
| `json_schema` | the answer is JSON that fits `schema` | |

Without `value`, a grader uses the `expected` of the case. With `field = "severity"` it looks at that
property of a JSON answer. An answer passes when all its graders pass.

**Where do cases come from?** From you. LLM Meter stores no prompts or answers on purpose, so there
is nothing to import. Write cases by hand, or export them from your own application.

**Keep personal data out.** Cases are committed to git, sent to every provider in the suite, and
copied with all answers into `runs/`. Do not use names, email addresses, tokens or customer texts.
`runs/` is ignored by git, but it is still on your disk.

## Reading the result

Models are compared on the same cases and the same trials. The report gives the difference in pass
rate with an interval of plausible values, and compares it with your `margin`:

| Result | Meaning |
| --- | --- |
| Quality holds | Even the pessimistic end of the interval is within the margin. |
| Quality drops | The whole interval is below zero, and it reaches past the margin. |
| Not enough evidence | Both are still possible, too many calls failed, there are too few cases, or the baseline itself passes less than half of them. |

**Small suites cannot prove that quality holds.** This is how many cases it takes if the two models
*never* differ. Each difference adds to it.

| Accepted drop | Cases needed, at least |
| --- | --- |
| 5 points | 58 |
| 10 points | 28 |

The example suite has 24 cases, so it can reveal a large drop but never confirm that 5 points hold.
The plan printed before each run tells you the same about your suite. Add cases, not trials: asking
the same question again says little about other questions.

Details that matter:

- **Refusals** count as failed answers, because that is what a user gets. They are also listed.
- **Failed calls** (network, HTTP errors) count as neither passed nor failed. They are listed, and if
  more than 5% of the pairs are missing there is no verdict.
- **Cut off answers** are graded as they are and listed. Raise `max_output_tokens` if you see any.
- **Unknown costs** are shown as unknown, never as $0.
- With several candidates, each interval is wider (Bonferroni), because one of many looks good by
  luck more easily.
- The method is a bootstrap over cases. [`stats.py`](src/llm_evals/stats.py) explains it, including
  why ten cases without any difference still do not count as proof.

### The LLM judge

`--judge` asks another model which of two answers is better, for tasks where no grader can tell. The
judge does not see model names, and a seeded coin decides which answer comes first. Its opinion and
its cost are shown separately and **never change the verdict**. It can easily cost more than the
models you compare; the dry run shows how much.

Do not trust it when

- you have not read some of its decisions yourself and agreed with them (they are in `results.jsonl`),
- it comes from the same provider as only one side,
- it picks the first answer much more or less than half of the time,
- many of its replies could not be read, or only a few cases were judged.

The report warns about all of these except the first, which only you can check.

## What keeps the cost under control

- `--max-cost` is required and covers the whole run: judge, retries and earlier attempts included.
- Before each call the tool reserves the most it could cost, based on the size of the request and the
  full output limit. If that does not fit, the call is not sent. Runs therefore stop a little early
  rather than late.
- A lost answer may have been billed. It counts at its highest possible cost and is not sent again
  automatically.
- A model without a price in [`pricing.json`](../src/LlmMeter.Gateway/Pricing/pricing.json) blocks the
  run.
- All calls carry the user `llm-evals` and the suite's `feature` (default `evals`), so you can see
  them in LLM Meter and give that feature a budget. A used-up budget stops the run, a rate limit
  makes it wait.

The limit relies on the price file. It does not know discounts, taxes or a price that changed
yesterday, so keep a spending limit at the provider as well. Do not resume the same run twice at the
same time.

## Using real providers

> **This costs money.** Start with `--dry-run`, then a `--max-cost` you would not mind losing, and
> set a budget for the feature `evals` in LLM Meter.

1. Give the **gateway** your provider keys. This tool never sees them. In development the gateway
   points to the mock, so set the addresses too:

   ```sh
   export Proxy__Providers__Anthropic__BaseUrl=https://api.anthropic.com
   export Proxy__Providers__Anthropic__ApiKey=...
   export Proxy__Providers__OpenAI__BaseUrl=https://api.openai.com
   export Proxy__Providers__OpenAI__ApiKey=...
   dotnet run --project src/LlmMeter.Gateway
   ```

   You only need the providers your suite uses.
2. Check that `pricing.json` still matches the provider's price page.
3. Set `LLM_METER_KEY` to the key of an LLM Meter app, as in the quick start.
4. `.venv/bin/llm-evals run suites/bug-triage.toml --max-cost 1`

The report says "mock output" whenever the answers came from a mock. If that label is missing, the
answers were real, and so is the bill.

## Limitations

- It has not been run against a real provider yet. Request formats follow the provider documentation
  of December 2026 (OpenAI Responses, Anthropic Messages).
- The result is about your cases. It is only as good as they are like your real traffic.
- One system prompt and one user message per case. No tools, images, streaming or conversations.
- The same prompt is used for every model. A cheaper model might do better with its own.
- Latency is measured from this machine, through the gateway, with parallel calls. Compare models
  within a run, not across runs or with numbers from elsewhere.
- Caching at the provider can make later trials cheaper and faster than your traffic would be.

## The code

A run goes through these files in order, and each can be read on its own:

| File | Job |
| --- | --- |
| [`suite.py`](src/llm_evals/suite.py), [`graders.py`](src/llm_evals/graders.py) | read and check the TOML file, grade answers |
| [`pricing.py`](src/llm_evals/pricing.py), [`cost_limit.py`](src/llm_evals/cost_limit.py) | costs and the hard limit |
| [`runner.py`](src/llm_evals/runner.py) | plans and sends the calls, a few at a time |
| [`providers.py`](src/llm_evals/providers.py), [`gateway.py`](src/llm_evals/gateway.py) | the two formats, HTTP and retries |
| [`judge.py`](src/llm_evals/judge.py) | the optional LLM judge |
| [`store.py`](src/llm_evals/store.py) | `results.jsonl`, reading it back for a resume |
| [`stats.py`](src/llm_evals/stats.py), [`analysis.py`](src/llm_evals/analysis.py) | intervals, verdicts, summaries |
| [`terminal.py`](src/llm_evals/terminal.py), [`report.py`](src/llm_evals/report.py) | output |

```sh
.venv/bin/pytest && .venv/bin/ruff check && .venv/bin/ruff format --check && .venv/bin/mypy
```
