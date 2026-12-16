import re
from pathlib import Path

import pytest

from llm_evals.cli import main
from llm_evals.store import RunStore
from llm_evals.suite import load_suite

EXAMPLE = str(Path(__file__).parents[1] / "suites/bug-triage.toml")


@pytest.fixture(autouse=True)
def clean_environment(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    monkeypatch.delenv("LLM_METER_KEY", raising=False)
    monkeypatch.chdir(tmp_path)


def test_the_demo_writes_a_labelled_self_contained_report(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    assert main(["demo", "--judge", "--out", "run"]) == 0
    assert "MOCK OUTPUT" in capsys.readouterr().out
    html = (tmp_path / "run/report.html").read_text()
    assert "MOCK OUTPUT" in html
    assert "claude-haiku-5-5 (mock)" in html
    assert not re.search(r"<script|<link|src=|https?://", html)


def test_answers_are_escaped_in_the_report(tmp_path: Path) -> None:
    suite = Path(EXAMPLE).read_text().replace("Nobody can sign in", "<script>alert(1)</script>")
    (tmp_path / "s.toml").write_text(suite)
    main(["demo", "--suite", "s.toml", "--out", "run"])
    html = (tmp_path / "run/report.html").read_text()
    assert "&lt;script&gt;alert(1)" in html
    assert "<script" not in html


def test_a_dry_run_needs_no_key_and_writes_nothing(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    assert main(["run", EXAMPLE, "--dry-run"]) == 0
    output = capsys.readouterr().out
    assert "Answers to get: 216" in output
    assert "too few to show that quality holds" in output
    assert list(tmp_path.iterdir()) == []


def test_max_cost_is_required(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["run", EXAMPLE]) == 2
    assert "--max-cost is required" in capsys.readouterr().err


@pytest.mark.parametrize("amount", ["0", "-1", "nan", "inf", "cheap"])
def test_max_cost_must_be_an_amount(amount: str) -> None:
    with pytest.raises(SystemExit):
        main(["run", EXAMPLE, f"--max-cost={amount}"])


def test_the_key_is_required(capsys: pytest.CaptureFixture[str]) -> None:
    assert main(["run", EXAMPLE, "--max-cost", "1"]) == 2
    assert "LLM_METER_KEY" in capsys.readouterr().err


def test_a_changed_suite_cannot_be_resumed(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    main(["demo", "--out", "run"])
    (tmp_path / "s.toml").write_text(Path(EXAMPLE).read_text().replace("4px", "5px"))
    assert main(["run", "s.toml", "--resume", "run", "--max-cost", "1"]) == 2
    assert "has changed" in capsys.readouterr().err


def test_report_rebuilds_the_html(tmp_path: Path) -> None:
    main(["demo", "--out", "run"])
    page = tmp_path / "run/report.html"
    before = page.read_text()
    page.unlink()
    assert main(["report", "run"]) == 0
    assert page.read_text() == before


def test_compare_across_runs_skips_changed_cases(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    (tmp_path / "s.toml").write_text(Path(EXAMPLE).read_text().replace("4px", "5px"))
    main(["demo", "--out", "a"])
    main(["demo", "--suite", "s.toml", "--out", "b"])
    capsys.readouterr()
    assert main(["compare", "a", "b", "--candidate", "gpt-6-luna"]) == 0
    output = capsys.readouterr().out
    assert "1 cases are left out" in output
    assert "23 cases, 69 pairs" in output


def test_an_existing_run_is_never_overwritten(capsys: pytest.CaptureFixture[str]) -> None:
    main(["demo", "--out", "run"])
    assert main(["demo", "--out", "run"]) == 2
    assert "already exists" in capsys.readouterr().err


def test_mock_and_real_runs_cannot_be_compared(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    main(["demo", "--out", "a"])
    RunStore.create(tmp_path / "b", load_suite(Path(EXAMPLE)), 3, "test")
    assert main(["compare", "a", "b", "--candidate", "gpt-6-luna"]) == 2
    assert "mock" in capsys.readouterr().err
