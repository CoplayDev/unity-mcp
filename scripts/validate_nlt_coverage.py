"""Validate the Claude suite's original fragments before producing a JUnit report."""
from __future__ import annotations

import argparse
from pathlib import Path
import re
import xml.etree.ElementTree as ET


EXPECTED = (
    *(f"NL-{i}" for i in range(5)),
    *(f"T-{letter}" for letter in "ABCDEFGHIJ"),
    *(f"GO-{i}" for i in range(11)),
)


def failure(test_id: str, message: str, source: ET.Element | None = None) -> ET.Element:
    case = ET.Element("testcase", name=test_id, classname="UnityMCP.NL-T")
    ET.SubElement(case, "failure", message=message)
    if source is not None:
        # Only copy plain evidence from an identified case, never markup or tail text.
        for child in source:
            if child.tag in {"system-out", "system-err"} and not len(child):
                ET.SubElement(case, child.tag).text = child.text
    return case


def problem(case: ET.Element) -> ET.Element | None:
    # Empty XML elements are falsey. Keep both diagnostics but count the case once.
    failed = case.find("failure")
    return failed if failed is not None else case.find("error")


def read_case(test_id: str, paths: list[Path]) -> ET.Element:
    if not paths:
        return failure(test_id, "Missing fragment")
    if len(paths) != 1:
        return failure(test_id, "Duplicate fragments in reports and _staging")
    try:
        case = ET.parse(paths[0]).getroot()
    except (OSError, ET.ParseError, LookupError, ValueError) as exc:
        return failure(test_id, f"Malformed XML: {exc}")
    return validate_case(test_id, case)


def validate_case(test_id: str, case: ET.Element) -> ET.Element:
    # Never repair a wrong ID from the filename or salvage the first case in a suite.
    if case.tag != "testcase" or case.find(".//testcase") is not None:
        return failure(test_id, "Expected exactly one testcase root")
    if not re.match(rf"^{re.escape(test_id)}\b", case.get("name", "")):
        return failure(test_id, "Testcase ID does not match the fragment filename")
    if problem(case) is not None:
        return case  # Keep the original failure, stack trace and evidence.
    if case.find("skipped") is not None:
        return failure(test_id, "Required test was skipped", case)
    if any(child.tag not in {"system-out", "system-err"} or len(child) for child in case):
        return failure(test_id, "Unexpected testcase content", case)
    # Text is evidence only inside the output elements. T-I intentionally logs failures
    # from invalid edits, so never infer a test result from words in those diagnostics.
    if (case.text or "").strip() or any((child.tail or "").strip() for child in case):
        return failure(test_id, "Unexpected text outside testcase output", case)
    for attr, value in case.attrib.items():
        key = attr.rsplit("}", 1)[-1].lower()
        # The prompts require child nodes for outcomes. Only status/result have
        # supported legacy spellings, so a custom marker cannot override them.
        if key in {"status", "result"}:
            if value.lower() not in {"run", "passed", "success"}:
                return failure(test_id, f"Non-passing {key} attribute", case)
        elif key not in {"name", "classname", "time", "file", "line", "assertions", "timestamp"}:
            return failure(test_id, f"Unexpected testcase attribute: {key}", case)
    return case


def fragment_paths(reports: Path) -> dict[str, list[Path]]:
    fragments: dict[str, list[Path]] = {}
    for directory in (reports, reports / "_staging"):
        for path in sorted(directory.glob("*_results.xml")):
            fragments.setdefault(path.name, []).append(path)
    return fragments


def suite_counts(suite: ET.Element) -> dict[str, str]:
    problems = [node.tag for case in suite if (node := problem(case)) is not None]
    # A required test that was skipped is converted to a coverage failure.
    return {
        "tests": str(len(suite)), "failures": str(problems.count("failure")),
        "errors": str(problems.count("error")), "skipped": "0",
    }


def collect(reports: Path) -> ET.Element:
    fragments = fragment_paths(reports)
    suite = ET.Element("testsuite", name="UnityMCP.NL-T")
    for test_id in EXPECTED:
        suite.append(read_case(test_id, fragments.pop(f"{test_id}_results.xml", [])))
    for index, name in enumerate(fragments, start=1):
        suite.append(failure(f"Unexpected-{index}", f"Unexpected fragment: {name!r}"))

    suite.attrib.update(suite_counts(suite))
    return suite


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--reports", type=Path, default=Path("reports"))
    parser.add_argument("--junit-out", type=Path, help="Write the aggregate even on failure")
    args = parser.parse_args()
    suite = collect(args.reports)
    if args.junit_out:
        args.junit_out.parent.mkdir(parents=True, exist_ok=True)
        root = ET.Element("testsuites")
        root.append(suite)
        ET.ElementTree(root).write(args.junit_out, encoding="utf-8", xml_declaration=True)

    failed = 0
    for case in suite:
        issue = problem(case)
        if issue is not None:
            failed += 1
            reason = issue.get("message") or issue.text or issue.tag
            print(f"FAIL {case.get('name')!r}: {reason!r}")
    print(f"NL/T/GO: {len(suite) - failed} passed, {failed} failed, {len(EXPECTED)} required.")
    return 2 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
