"""Decide whether to retry a complete NL/T/GO pass and preserve its first attempt."""
from __future__ import annotations

import argparse
from pathlib import Path

from validate_nlt_coverage import EXPECTED, fragment_paths, problem, read_case


def prepare_retry(reports: Path, group: str) -> bool:
    fragments = fragment_paths(reports)
    originals = []
    retry = False
    for test_id in EXPECTED:
        if not test_id.startswith(f"{group}-"):
            continue
        paths = fragments.get(f"{test_id}_results.xml", [])
        if len(paths) > 1:
            # Keep conflicting evidence visible to the final gate.
            return False
        originals.extend(paths)
        if not paths or paths[0].stat().st_size == 0:
            retry = True
        elif group == "NL" and problem(read_case(test_id, paths)) is not None:
            # Only NL retries failed results. T and GO retry missing reports only.
            retry = True

    if retry:
        # Each retry prompt rewrites the entire pass. A partial second attempt
        # must not inherit passing results from the first one.
        snapshot = reports / "_snapshots" / group
        snapshot.mkdir(parents=True)
        for path in originals:
            destination = snapshot / path.relative_to(reports)
            destination.parent.mkdir(exist_ok=True)
            path.rename(destination)
    return retry


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("group", choices=("NL", "T", "GO"))
    retry = prepare_retry(Path("reports"), parser.parse_args().group)
    print(f"retry={str(retry).lower()}")
