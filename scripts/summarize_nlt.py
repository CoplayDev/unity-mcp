"""Render the full NL/T/GO artifact and compact job summary from the same JUnit cases."""
from __future__ import annotations

import argparse
from collections import Counter
from html import escape
from pathlib import Path
import re
import xml.etree.ElementTree as ET

from validate_nlt_coverage import EXPECTED, problem, suite_counts, validate_case


def read_suite(path: Path) -> list[ET.Element]:
    root = ET.parse(path).getroot()
    suite = root[0] if root.tag == "testsuites" and len(root) == 1 else root
    if suite.tag != "testsuite" or any(case.tag != "testcase" for case in suite):
        raise ValueError("Expected a single suite of testcase elements")
    for key, value in suite_counts(suite).items():
        if root.get(key, value) != value or suite.get(key, value) != value:
            raise ValueError(f"Inconsistent {key} count")
    return list(suite)


def excerpt(text: str) -> str:
    """Bound each channel separately so long stdout cannot crowd out stderr."""
    lines = text.strip().splitlines()
    body = "\n".join(lines[:8])
    if len(lines) > 8 or len(body) > 800:
        body = body[:800].rstrip() + "\n…(truncated)"
    return f"<pre>{escape(body)}</pre>"


def details(case: ET.Element, title: str, failed: bool) -> str:
    lines = [f"### {title} — {'FAIL' if failed else 'PASS'}"]
    for tag in ("system-out", "system-err", "failure", "error", "skipped"):
        messages = []
        for node in case.findall(tag):
            messages.extend(value for value in (node.get("message"), node.text) if value and value.strip())
        if messages:
            lines.extend([f"**{tag}**", excerpt("\n".join(messages))])
    return "\n\n".join(lines)


def summarize(cases: list[ET.Element]) -> tuple[str, str, bool]:
    checklist, blocks, failed_blocks = [], [], []
    seen: Counter[str] = Counter()
    for case in cases:
        name = case.get("name", "")
        match = re.match(r"^(NL-\d+|T-[A-Z]|GO-\d+)\b", name)
        test_id = match.group(1) if match else ""
        seen[test_id] += 1
        failed = test_id not in EXPECTED or seen[test_id] > 1 or problem(case) is not None
        if not failed and problem(validate_case(test_id, case)) is not None:
            raise ValueError(f"Inconsistent outcome for {test_id}")
        title = escape(" ".join(name.split())[:240] or "(unnamed)")
        checklist.append(f"- [ ] {title} (fail)" if failed else f"- [x] {title}")
        block = details(case, title, failed)
        blocks.append(block)
        if failed:
            failed_blocks.append(block)

    missing = [tid for tid in EXPECTED if not seen[tid]]
    checklist.extend(f"- [ ] {tid} (not run)" for tid in missing)
    complete = not missing and len(cases) == len(EXPECTED)
    passed = len(cases) - len(failed_blocks)
    header = (
        "# Unity NL/T/GO Suite Test Results\n\n"
        f"Totals: {passed} passed, {len(failed_blocks)} failed, {len(cases)} total\n\n"
        "## Test Checklist\n" + "\n".join(checklist) + "\n\n"
    )
    artifact = header + "## Test Details (trimmed)\n\n" + "\n\n".join(blocks) + "\n"
    summary = header
    if failed_blocks:
        summary += "## Failing Test Details\n\n" + "\n\n".join(failed_blocks)
    elif complete:
        summary += "_All tests passed. See the artifact for per-test details._"
    else:
        summary += "_Incomplete JUnit report._"
    return artifact, summary, complete


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("junit", type=Path)
    parser.add_argument("markdown", type=Path)
    args = parser.parse_args()
    try:
        artifact, summary, complete = summarize(read_suite(args.junit))
    except (OSError, ET.ParseError, LookupError, ValueError):
        artifact = summary = "_JUnit report is missing, unreadable or inconsistent._\n"
        complete = False

    args.markdown.parent.mkdir(parents=True, exist_ok=True)
    args.markdown.write_text(artifact, encoding="utf-8")
    print(summary)
    # The validation step owns pass/fail. Signal missing or incomplete input here.
    return 0 if complete else 2


if __name__ == "__main__":
    raise SystemExit(main())
