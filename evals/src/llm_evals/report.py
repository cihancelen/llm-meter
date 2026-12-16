"""Writes a run as one HTML file without scripts or external requests."""

from collections import defaultdict
from html import escape
from importlib.resources import files
from pathlib import Path

from llm_evals import text
from llm_evals.analysis import Analysis, Comparison, JudgeSummary, ModelSummary
from llm_evals.stats import Verdict
from llm_evals.store import AnswerRecord, Run
from llm_evals.terminal import problems

ICONS = {Verdict.HOLDS: "✓", Verdict.DROPS: "▼", Verdict.NOT_ENOUGH_EVIDENCE: "?"}


def write_report(run: Run, analysis: Analysis) -> Path:
    path = run.path / "report.html"
    path.write_text(render(run, analysis), "utf-8")
    return path


def render(run: Run, analysis: Analysis) -> str:
    suite = run.suite
    css = (files("llm_evals") / "report.css").read_text("utf-8")
    title = f"{suite.name}{' (mock)' if run.is_mock else ''}"
    banners = ""
    if run.is_mock:
        banners += f'<p class="banner mock" role="note">{escape(text.MOCK_NOTICE)}</p>'
    if run.stopped:
        banners += f'<p class="banner" role="note"><b>Incomplete run.</b> {escape(run.stopped)}</p>'
    return f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="light dark">
<title>{escape(title)} · LLM Meter evals</title>
<style>{css}</style>
</head>
<body>
<main>
<header>
<p class="kicker">LLM Meter evals</p>
<h1>{escape(title)}</h1>
<p class="lead">{escape(suite.description)}</p>
</header>
{banners}
{_verdicts(run, analysis)}
{_models(run, analysis)}
{_judge(run, analysis)}
{_cases(run)}
{_details(run, analysis)}
</main>
</body>
</html>
"""


def _verdicts(run: Run, analysis: Analysis) -> str:
    baseline = escape(text.display_name(run.suite.baseline, run.is_mock))
    cards = "".join(_verdict(run, c, _scale(analysis)) for c in analysis.comparisons)
    return f"""<section aria-labelledby="verdicts">
<h2 id="verdicts">Can it replace {baseline}?</h2>
<div class="verdicts">{cards}</div>
</section>"""


def _verdict(run: Run, comparison: Comparison, scale: float) -> str:
    name = escape(text.display_name(comparison.candidate, run.is_mock))
    saving = text.saving(comparison.saving, comparison.saving_interval)
    return f"""<article class="verdict {comparison.verdict}">
<h3>{name}</h3>
<p class="outcome"><span class="icon" aria-hidden="true">{ICONS[comparison.verdict]}</span>
{text.VERDICTS[comparison.verdict]}</p>
<p>{escape(comparison.reason)}</p>
<dl>
<div><dt>Quality</dt><dd>{text.points(comparison.drop)}</dd></div>
<div><dt>Cost</dt><dd>{escape(saving)}</dd></div>
</dl>
{_interval_plot(comparison, scale)}
<p class="fine">{comparison.cases} cases, {comparison.pairs} of {comparison.planned_pairs} pairs,
{comparison.confidence:.1%} confidence. Shaded: no drop, or an accepted one.</p>
</article>"""


def _scale(analysis: Analysis) -> float:
    """One axis for all candidates, so their bars can be compared."""
    edges = [c.margin for c in analysis.comparisons]
    for comparison in analysis.comparisons:
        if comparison.difference:
            edges += [abs(comparison.difference.low), abs(comparison.difference.high)]
    return min(1.0, (int(max(edges) * 10) + 1) / 10)


def _interval_plot(comparison: Comparison, scale: float) -> str:
    if comparison.difference is None or comparison.drop is None:
        return ""

    def position(value: float) -> float:
        return (value + scale) / (2 * scale) * 100

    low, high = position(comparison.difference.low), position(comparison.difference.high)
    allowed = position(-comparison.margin)
    label = (
        f"Quality difference {text.points(comparison.drop)}, interval "
        f"{text.points_range(comparison.difference)}. Accepted drop: "
        f"{comparison.margin * 100:g} points."
    )
    return f"""<div class="plot" role="img" aria-label="{escape(label)}" title="{escape(label)}">
<div class="track">
<span class="accepted" style="left:{allowed:.2f}%"></span>
<span class="zero"></span>
<span class="range" style="left:{low:.2f}%;width:{high - low:.2f}%"></span>
<span class="dot" style="left:{position(comparison.drop):.2f}%"></span>
</div>
<div class="axis"><span>{-scale * 100:.0f}</span><span>no difference</span>
<span>+{scale * 100:.0f} points</span></div>
</div>"""


def _models(run: Run, analysis: Analysis) -> str:
    rows = "".join(_model_row(run, m) for m in analysis.models)
    graders = sorted({name for m in analysis.models for name in m.grader_rates})
    grader_head = "".join(f'<th scope="col">{escape(g)}</th>' for g in graders)
    grader_rows = "".join(
        f'<tr><th scope="row">{escape(text.display_name(m.model.name, run.is_mock))}</th>'
        + "".join(f"<td>{text.percent(m.grader_rates.get(g))}</td>" for g in graders)
        + "</tr>"
        for m in analysis.models
    )
    return f"""<section aria-labelledby="models">
<h2 id="models">Quality, cost and speed</h2>
<div class="scroll"><table>
<thead><tr><th scope="col">Model</th><th scope="col">Passed</th><th scope="col">95% interval</th>
<th scope="col">Cost per 1,000 calls</th><th scope="col">Median time</th><th scope="col">p95</th>
<th scope="col">Cost of this run</th><th scope="col" class="text">Problems</th></tr></thead>
<tbody>{rows}</tbody></table></div>
<p class="fine">An answer passes when all its graders pass. A refusal counts as a failed answer.
A failed call counts as neither: it is left out of the pass rate and listed under problems.</p>
<h3>Passed, by grader</h3>
<div class="scroll"><table><thead><tr><th scope="col">Model</th>{grader_head}</tr></thead>
<tbody>{grader_rows}</tbody></table></div>
</section>"""


def _model_row(run: Run, summary: ModelSummary) -> str:
    m = summary
    role = '<span class="tag">baseline</span>' if m.model.name == run.suite.baseline else ""
    served = f"<small>answered by {escape(', '.join(m.served_models))}</small>"
    bar = f'<span class="bar"><i style="width:{(m.pass_rate or 0) * 100:.1f}%"></i></span>'
    unknown = " + unknown" if m.unknown_costs else ""
    found = problems(m.refusals, m.truncated, m.errors, m.not_run, m.unknown_costs)
    return f"""<tr>
<th scope="row">{escape(text.display_name(m.model.name, run.is_mock))} {role}
{served if m.served_models else ""}</th>
<td>{text.percent(m.pass_rate)}{bar}</td>
<td>{text.percent_range(m.pass_interval)}</td>
<td>{text.money(m.cost_per_thousand)}</td>
<td>{text.milliseconds(m.latency_median)}</td>
<td>{text.milliseconds(m.latency_p95)}</td>
<td>{text.money(m.total_cost)}{unknown}</td>
<td class="text">{escape(found)}</td>
</tr>"""


def _judge(run: Run, analysis: Analysis) -> str:
    if not analysis.judge or run.suite.judge is None:
        return ""
    judge = escape(text.display_name(run.suite.judge.model.id, run.is_mock))
    unknown = f" ({analysis.judge_unknown_costs} unknown)" if analysis.judge_unknown_costs else ""
    rows = "".join(_judge_row(run, j) for j in analysis.judge)
    warnings = "".join(
        f"<li><b>{escape(j.candidate)}:</b> {escape(w)}</li>"
        for j in analysis.judge
        for w in j.warnings
    )
    caution = f'<ul class="warnings">{warnings}</ul>' if warnings else ""
    return f"""<section aria-labelledby="judge">
<h2 id="judge">The judge's opinion</h2>
<p>{judge} compared each answer with the baseline's, without names and in random order. This is a
second opinion and not part of the verdict above. It cost
{text.money(analysis.judge_cost)}{unknown}, which is not included in the cost of any model.</p>
{caution}
<div class="scroll"><table><thead><tr><th scope="col">Model</th><th scope="col">Better</th>
<th scope="col">Worse</th><th scope="col">Tie</th><th scope="col">No result</th>
<th scope="col">Preference, -1 to 1</th><th scope="col">Picked the first shown</th></tr></thead>
<tbody>{rows}</tbody></table></div>
</section>"""


def _judge_row(run: Run, judge: JudgeSummary) -> str:
    preference = "n/a"
    if judge.preference is not None and judge.preference_interval is not None:
        low, high = judge.preference_interval.low, judge.preference_interval.high
        preference = f"{judge.preference:+.2f} ({low:+.2f} to {high:+.2f})"
    return f"""<tr><th scope="row">{escape(text.display_name(judge.candidate, run.is_mock))}</th>
<td>{judge.candidate_wins}</td><td>{judge.baseline_wins}</td><td>{judge.ties}</td>
<td>{judge.unusable + judge.errors}</td><td>{preference}</td>
<td>{judge.first_shown_wins} of {judge.decided}</td></tr>"""


def _cases(run: Run) -> str:
    answers: dict[tuple[str, str], list[AnswerRecord]] = defaultdict(list)
    for record in sorted(run.answers.values(), key=lambda a: a.trial):
        answers[record.case, record.model].append(record)

    def passed(case: str, model: str) -> int:
        return sum(a.passed for a in answers[case, model])

    models = [m.name for m in run.suite.models]
    # Cases on which the models differ most are the ones worth reading, so they come first.
    ordered = sorted(
        run.suite.cases,
        key=lambda c: min(passed(c.id, m) for m in models) - max(passed(c.id, m) for m in models),
    )
    rows = []
    for case in ordered:
        cells = "".join(_case_cell(m, answers[case.id, m]) for m in models)
        texts = "".join(_answers(m, answers[case.id, m], run.is_mock) for m in models)
        rows.append(
            f"""<details><summary><span class="case">{escape(case.id)}</span>{cells}</summary>
<div class="body"><h4>Input</h4><pre>{escape(case.input)}</pre>{texts}</div></details>"""
        )
    head = "".join(f"<span>{escape(text.display_name(m, run.is_mock))}</span>" for m in models)
    return f"""<section aria-labelledby="cases">
<h2 id="cases">Case by case</h2>
<p>How many trials passed. The biggest differences come first. Open a case to read the answers.</p>
<div class="cases" style="--models:{len(models)}">
<div class="case-head"><span>Case</span>{head}</div>{"".join(rows)}</div>
</section>"""


def _case_cell(model: str, records: list[AnswerRecord]) -> str:
    graded = [a for a in records if a.outcome != "error"]
    passed = sum(a.passed for a in graded)
    if not graded:
        return f'<span class="cell none" title="{escape(model)}">no answer</span>'
    state, icon = (
        ("all", "✓") if passed == len(graded) else ("some", "◐") if passed else ("no", "✗")
    )
    return (
        f'<span class="cell {state}" title="{escape(model)}">{icon} {passed}/{len(graded)}</span>'
    )


def _answers(model: str, records: list[AnswerRecord], is_mock: bool) -> str:
    items = []
    for record in records:
        failed = "; ".join(f"{g.grader}: {g.detail}" for g in record.grades if not g.passed)
        if record.outcome == "error":
            status = f"call failed ({record.call.error})"
        elif record.outcome == "refusal":
            status = "refused, counts as failed"
        else:
            status = "passed" if record.passed else f"failed ({failed})"
            if record.outcome == "truncated":
                status += ", cut off at the output limit"
        items.append(
            f"<li><p>Trial {record.trial}: {escape(status)}</p>"
            f"<pre>{escape(record.text) or '(empty)'}</pre></li>"
        )
    name = escape(text.display_name(model, is_mock))
    return f"<h4>{name}</h4><ul>{''.join(items) or '<li>Not run.</li>'}</ul>"


def _details(run: Run, analysis: Analysis) -> str:
    suite = run.suite
    facts = {
        "Started": run.started_at,
        "Suite hash": suite.hash[:16],
        "Trials per case": str(run.trials),
        "Output limit": f"{suite.max_output_tokens} tokens, reasoning included",
        "Price file": run.price_version,
        "Feature in LLM Meter": suite.feature,
        "Counted against --max-cost": text.money(analysis.charged),
        "Random seed": str(suite.seed),
    }
    for model in suite.models:
        facts[f"Parameters of {model.name}"] = f"{model.provider} {model.id} {model.params or ''}"
    rows = "".join(f"<div><dt>{escape(k)}</dt><dd>{escape(v)}</dd></div>" for k, v in facts.items())
    return f"""<section aria-labelledby="method">
<h2 id="method">How to read this</h2>
<ul class="method">
<li>Models are compared on the same cases and trials. The intervals resample whole cases, 10,000
times, so repeating a case does not pretend to be new evidence.</li>
<li><b>Quality holds</b> means that even the pessimistic end of the interval is within the accepted
drop of {suite.margin * 100:g} points (the shaded area). It does not mean the models are equal.</li>
<li><b>Not enough evidence</b> is a result too: these cases cannot tell. Add cases, not trials.</li>
<li>The result covers these cases only. It is as useful as they are like your traffic.</li>
<li>Costs come from the token counts of each answer and the gateway's price file. Times include the
gateway and your network.</li>
</ul>
<dl class="facts">{rows}</dl>
</section>"""
