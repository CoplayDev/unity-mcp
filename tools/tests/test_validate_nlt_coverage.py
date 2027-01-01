"""Run the same NL/T/GO fragment gate as CI, including its JUnit output."""
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

import pytest


ROOT = Path(__file__).resolve().parents[2]
GATE = ROOT / "scripts" / "validate_nlt_coverage.py"
WORKFLOW = ROOT / ".github" / "workflows" / "claude-nl-suite.yml"
IDS = [f"NL-{n}" for n in range(5)] + [f"T-{c}" for c in "ABCDEFGHIJ"] + [f"GO-{n}" for n in range(11)]


@pytest.fixture
def reports(tmp_path):
    directory = tmp_path / "reports"
    directory.mkdir()
    for tid in IDS:
        (directory / f"{tid}_results.xml").write_text(
            f'<testcase name="{tid} — example"><system-out>verified</system-out></testcase>',
            encoding="utf-8",
        )
    return directory


def run_gate(reports, expected_exit):
    junit = reports / "junit-nl-suite.xml"
    result = subprocess.run(
        [sys.executable, str(GATE), "--reports", str(reports), "--junit-out", str(junit)],
        capture_output=True, text=True,
    )
    assert result.returncode == expected_exit, result.stdout + result.stderr
    return ET.parse(junit).find("testsuite")


def test_all_required_fragments_pass_including_staged_only(reports):
    staging = reports / "_staging"
    staging.mkdir()
    path = reports / "GO-10_results.xml"
    path.rename(staging / path.name)
    suite = run_gate(reports, 0)
    assert [tc.get("name").split()[0] for tc in suite] == IDS
    assert suite.get("tests") == "26"
    assert suite.get("failures") == suite.get("errors") == "0"


@pytest.mark.parametrize("bad", [
    None,
    "",
    'junk<testcase name="GO-1"/>',
    '<testcase name="GO-10"/>',  # starts with GO-1, but is a different case
    '<testcase name="GO-1"><skipped/></testcase>',
    '<testcase name="GO-1" status="notrun"/>',
    '<testcase name="GO-1" result="failed"/>',
    '<testcase name="GO-1" skipped="true"/>',
    '<testcase name="GO-1" disabled="true" result="passed"/>',
    '<testcase name="GO-1" failure="assertion failed"/>',
    '<testcase name="GO-1" error="timeout"/>',
    '<testcase name="GO-1" xmlns:r="urn:test" r:failed="1"/>',
    '<testcase name="GO-1" status="passed" Result="failed"/>',
    '<testcase name="GO-1" outcome="failed"/>',
    '<testcase name="GO-1" state="Skipped" status="passed"/>',
    '<testcase name="GO-1" executed="false"/>',
    '<testcase name="GO-1" Success="false"/>',
    '<testcase name="GO-1" xmlns:r="urn:test" r:passed="0"/>',
    '<testcase name="GO-1">FAILED: assertion was false</testcase>',
    '<testcase name="GO-1"><![CDATA[unexpected text]]><system-out>ok</system-out></testcase>',
    '<testcase name="GO-1"><system-out>started</system-out>FAILED</testcase>',
    '<testcase name="GO-1"><system-err/>aborted<system-out>ok</system-out></testcase>',
    '<testcase name="GO-1" failure="yes"><failure message="original">trace</failure></testcase>',
    '<testcase name="GO-1"><failure message="original failure"/></testcase>',
    '<testcase name="GO-1"><error>original error</error></testcase>',
    '<testcase name="GO-1"><testcase name="GO-1"><failure/></testcase></testcase>',
    '<testsuite><testcase name="GO-1"/><testcase name="GO-1"><failure/></testcase></testsuite>',
])
def test_invalid_result_fails_the_gate_and_the_aggregate(reports, bad):
    fragment = reports / "GO-1_results.xml"
    if bad is None:
        fragment.unlink()
    else:
        fragment.write_text(bad, encoding="utf-8")
    suite = run_gate(reports, 2)
    assert int(suite.get("failures")) + int(suite.get("errors")) == 1
    case = suite.find("testcase[@name='GO-1']")
    assert case.find("failure") is not None or case.find("error") is not None
    if bad and "original" in bad:
        assert ET.tostring(case, encoding="unicode").replace(" />", "/>") == bad


def test_passes_allow_minimal_cases_and_keep_diagnostics_as_text(reports):
    (reports / "GO-1_results.xml").write_text('<testcase name="GO-1"/>')
    (reports / "T-I_results.xml").write_text(
        '<testcase name="T-I" status="run" result="Passed" time="0.1">\n'
        '  <system-out><![CDATA[expected <failure/> on invalid input]]></system-out>\n'
        '  <system-err>error &amp; warning captured</system-err>\n'
        '</testcase>'
    )
    suite = run_gate(reports, 0)
    case = suite.find("testcase[@name='T-I']")
    assert case.findtext("system-out") == "expected <failure/> on invalid input"
    assert case.findtext("system-err") == "error & warning captured"


def test_error_and_failure_count_as_one_failed_case_with_both_diagnostics(reports: Path) -> None:
    (reports / "NL-4_results.xml").write_text(
        '<testcase name="NL-4"><failure>assertion</failure><error>trace</error></testcase>'
    )
    suite = run_gate(reports, 2)
    assert suite.get("tests") == "26"
    assert int(suite.get("failures")) + int(suite.get("errors")) == 1
    assert suite.findtext("testcase[@name='NL-4']/failure") == "assertion"
    assert suite.findtext("testcase[@name='NL-4']/error") == "trace"


def test_staged_duplicate_cannot_be_hidden_by_a_passing_fragment(reports):
    staged = reports / "_staging"
    staged.mkdir()
    (staged / "T-B_results.xml").write_text('<testcase name="T-B"><failure/></testcase>')
    suite = run_gate(reports, 2)
    assert "Duplicate" in suite.find("testcase[@name='T-B']/failure").get("message")


def test_duplicate_id_in_unexpected_file_also_fails(reports):
    (reports / "extra_results.xml").write_text('<testcase name="NL-0"><error/></testcase>')
    suite = run_gate(reports, 2)
    assert suite.get("failures") == "1"
    assert "extra_results.xml" in suite.find(".//failure").get("message")


def test_local_and_ci_entrypoints_require_go_results(reports):
    workflow = WORKFLOW.read_text(encoding="utf-8")
    assert 'bash scripts/validate-nlt-coverage.sh --junit-out "$JUNIT_OUT"' in workflow
    scripts = reports.parent / "scripts"
    scripts.mkdir()
    for script in (GATE, ROOT / "scripts" / "validate-nlt-coverage.sh"):
        shutil.copy(script, scripts)
    command = ["bash", str(scripts / "validate-nlt-coverage.sh")]
    assert subprocess.run(command, cwd=reports).returncode == 0
    for fragment in reports.glob("GO-*_results.xml"):
        fragment.unlink()
    result = subprocess.run(command, cwd=reports, capture_output=True, text=True)
    assert result.returncode == 2
    assert "11 failed" in result.stdout


def prepare_retry(reports: Path, group: str) -> bool:
    result = subprocess.run(
        [sys.executable, str(ROOT / "scripts" / "prepare_nlt_retry.py"), group],
        cwd=reports.parent, text=True, capture_output=True, check=True,
    )
    assert result.stdout.strip() in {"retry=true", "retry=false"}
    return result.stdout.strip() == "retry=true"


@pytest.mark.parametrize("fragment", [
    "<testcase", '<testcase name="NL-4"><skipped/></testcase>',
    '<testcase name="NL-4" state="Skipped"/>', '<testcase name="NL-4"><error/></testcase>',
])
def test_nl_retry_uses_the_gate_and_keeps_staged_evidence(reports: Path, fragment: str) -> None:
    original = reports / "NL-4_results.xml"
    original.unlink()
    staging = reports / "_staging"
    staging.mkdir()
    (staging / original.name).write_text(fragment)
    assert prepare_retry(reports, "NL")
    archived = reports / "_snapshots" / "NL" / "_staging" / original.name
    assert archived.read_text() == fragment
    assert not (staging / original.name).exists()
    assert (reports / "T-A_results.xml").is_file()
    original.write_text('<testcase name="NL-4"/>')
    # An incomplete retry cannot borrow successful cases from the first attempt.
    assert run_gate(reports, 2).get("failures") == "4"
    for n in range(4):
        (reports / f"NL-{n}_results.xml").write_text(f'<testcase name="NL-{n}"/>')
    run_gate(reports, 0)


def test_diagnostic_text_does_not_trigger_a_retry(reports: Path) -> None:
    (reports / "NL-4_results.xml").write_text(
        '<testcase name="NL-4"><system-err><![CDATA[<error> log]]></system-err></testcase>'
    )
    assert not prepare_retry(reports, "NL")
    run_gate(reports, 0)


@pytest.mark.parametrize("group,case", [("NL", "NL-0"), ("T", "T-A"), ("GO", "GO-0")])
def test_missing_case_starts_a_fresh_attempt_only_for_that_group(
    reports: Path, group: str, case: str,
) -> None:
    (reports / f"{case}_results.xml").unlink()
    assert prepare_retry(reports, group)
    assert not list(reports.glob(f"{group}-*_results.xml"))
    expected = sum(tid.startswith(f"{group}-") for tid in IDS)
    assert int(run_gate(reports, 2).get("failures")) == expected


@pytest.mark.parametrize("group,case", [("T", "T-A"), ("GO", "GO-1")])
def test_t_and_go_still_only_retry_missing_or_empty_reports(reports: Path, group: str, case: str) -> None:
    path = reports / f"{case}_results.xml"
    path.write_text(f'<testcase name="{case}"><failure/></testcase>')
    assert not prepare_retry(reports, group)
    run_gate(reports, 2)
    path.write_bytes(b"")
    assert prepare_retry(reports, group)


def test_retry_does_not_hide_duplicates_even_if_another_result_is_missing(reports: Path) -> None:
    staged = reports / "_staging"
    staged.mkdir()
    duplicate = staged / "NL-0_results.xml"
    duplicate.write_text('<testcase name="NL-0"/>')
    (reports / "NL-1_results.xml").unlink()
    assert not prepare_retry(reports, "NL")
    assert duplicate.is_file()
    suite = run_gate(reports, 2)
    assert "Duplicate" in suite.find("testcase[@name='NL-0']/failure").get("message")


def test_workflow_requires_an_explicit_retry_decision_and_uploads_first_attempts() -> None:
    workflow = WORKFLOW.read_text(encoding="utf-8")
    for group in ("NL", "T", "GO"):
        assert f'python3 scripts/prepare_nlt_retry.py {group} >> "$GITHUB_OUTPUT"' in workflow
        assert f"if: steps.{group.lower()}_cov.outputs.retry == 'true'" in workflow
    assert "reports/_snapshots/**/*_results.xml" in workflow
    assert 'python3 scripts/summarize_nlt.py "$JUNIT_OUT" "$MD_OUT" >> "$GITHUB_STEP_SUMMARY"' in workflow


def render(reports: Path, expected_exit: int = 0) -> tuple[str, str]:
    markdown = reports / "junit-nl-suite.md"
    result = subprocess.run([
        sys.executable, str(ROOT / "scripts" / "summarize_nlt.py"),
        str(reports / "junit-nl-suite.xml"), str(markdown),
    ], capture_output=True, text=True)
    assert result.returncode == expected_exit, result.stderr
    return markdown.read_text(encoding="utf-8"), result.stdout


def test_failed_evidence_survives_markdown_syntax_and_truncated_stdout(reports: Path) -> None:
    (reports / "NL-4_results.xml").write_text(
        '<testcase name="NL-4"><system-out>' + 'A' * 900 + '</system-out>'
        '<system-err><![CDATA[### fake heading\n```\nERR-EVIDENCE]]></system-err>'
        '<failure message="failed">trace</failure></testcase>'
    )
    run_gate(reports, 2)
    for text in render(reports):
        assert "25 passed, 1 failed, 26 total" in text
        assert "system-out" in text and "system-err" in text
        assert "ERR-EVIDENCE" in text and "trace" in text
        assert "truncated" in text and "A" * 900 not in text
        assert "All tests passed" not in text


def test_only_failed_details_belong_in_job_summary(reports: Path) -> None:
    (reports / "T-I_results.xml").write_text('<testcase name="T-I"><system-err>PASS-LOG</system-err></testcase>')
    run_gate(reports, 0)
    artifact, summary = render(reports)
    assert "PASS-LOG" in artifact and "PASS-LOG" not in summary
    assert "All tests passed" in summary
    (reports / "T-I_results.xml").write_text(
        '<testcase name="T-I"><error/><system-err>ERROR-ONLY</system-err></testcase>'
    )
    run_gate(reports, 2)
    for text in render(reports):
        assert "ERROR-ONLY" in text
        assert "All tests passed" not in text


@pytest.mark.parametrize("xml", [
    None, "<broken", "<testsuites/>", '<testsuite><testcase name="T-A"/></testsuite>',
])
def test_summary_cannot_announce_success_without_a_complete_suite(reports: Path, xml: str | None) -> None:
    if xml is not None:
        (reports / "junit-nl-suite.xml").write_text(xml)
    for text in render(reports, 2):
        assert text.strip() and "All tests passed" not in text


@pytest.mark.parametrize("change", ["wrong-root", "extra-suite", "counts", "outcome", "duplicate"])
def test_summary_rejects_contradictory_or_replaced_junit(reports: Path, change: str) -> None:
    suite = run_gate(reports, 0)
    root = ET.Element("testsuites")
    root.append(suite)
    if change == "wrong-root":
        root.tag = "report"
    elif change == "extra-suite":
        ET.SubElement(root, "testsuite", failures="1")
    elif change == "counts":
        suite.set("failures", "1")
    elif change == "outcome":
        suite[0].set("outcome", "failed")
    else:
        suite[0].set("name", "NL-1")
    ET.ElementTree(root).write(reports / "junit-nl-suite.xml")
    for text in render(reports, 2):
        assert "All tests passed" not in text


@pytest.mark.parametrize("marker", [
    'ignored="true"', 'cancelled="true"', 'fail="true"', 'isSkipped="true"',
    'xmlns:x="urn:test" x:Aborted="true"', 'result="failed"',
])
def test_unrecognized_outcome_cannot_pass_or_erase_diagnostics(reports: Path, marker: str) -> None:
    (reports / "GO-10_results.xml").write_text(
        f'<testcase name="GO-10" {marker}><system-err>UNEXECUTED</system-err></testcase>'
    )
    run_gate(reports, 2)
    for text in render(reports):
        assert "UNEXECUTED" in text
        assert "All tests passed" not in text


def test_skip_rejection_keeps_plain_evidence_and_excludes_unexpected_text(reports: Path) -> None:
    (reports / "T-I_results.xml").write_text(
        '<testcase name="T-I"><skipped/><system-out>evidence</system-out>bad tail'
        '<system-err>details</system-err></testcase>'
    )
    suite = run_gate(reports, 2)
    assert "bad tail" not in ET.tostring(suite, encoding="unicode")
    for text in render(reports):
        assert "evidence" in text and "details" in text
