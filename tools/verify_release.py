"""Read-only checks shared by the stable and beta release workflows."""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys


def git(*args: str) -> str:
    # git show returns the blob itself. Preserve its line endings and trailing whitespace.
    return subprocess.check_output(["git", *args]).decode("utf-8")


def _unique_object(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key {key!r} in a release manifest.")
        result[key] = value
    return result


def check_branches(candidate: str, main: str | None = None) -> None:
    expected = {"refs/heads/beta": candidate}
    if main:
        expected["refs/heads/main"] = main
    refs = git("ls-remote", "--refs", "origin", *expected)
    actual = {ref: sha for sha, ref in (line.split() for line in refs.splitlines())}
    for ref, sha in expected.items():
        if actual.get(ref) != sha:
            raise ValueError(f"{ref} moved from {sha} to {actual.get(ref)}. Run all release gates again.")


# Only these version values may differ from the tested tree. Compare the rest of
# each file too, since pyproject.toml and the manifests also control dependencies.
VERSION_FIELDS = {
    "MCPForUnity/package.json": None,
    "manifest.json": None,
    "Server/pyproject.toml": r'(?m)^(version = ")[^"\r\n]+("\r?)$',
    "Server/uv.lock": r'(?m)^(name = "mcpforunityserver"\r?\nversion = ")[^"\r\n]+("\r?)$',
    "Server/README.md": r'(git\+https://github\.com/CoplayDev/unity-mcp@v)\d+\.\d+\.\d+(#subdirectory=Server)',
}


def check_bump(candidate: str, version: str) -> None:
    # With "none", a fully aligned stable candidate may need no version commit.
    if (git("rev-parse", "HEAD").strip() != candidate
            and git("show", "-s", "--format=%P", "HEAD").strip() != candidate):
        raise ValueError("Expected the tested candidate or a single version commit on it.")
    changed = git("diff", "--no-renames", "--name-only", candidate, "HEAD").splitlines()
    unexpected = set(changed) - VERSION_FIELDS.keys()
    if unexpected or git("diff", "--summary", candidate, "HEAD"):
        raise ValueError(f"Unexpected paths or mode changes in the release: {changed}")
    for path, pattern in VERSION_FIELDS.items():
        before = git("show", f"{candidate}:{path}")
        after = git("show", f"HEAD:{path}")
        if pattern is None:
            expected = json.loads(before, object_pairs_hook=_unique_object)
            expected["version"] = version
            actual = json.loads(after, object_pairs_hook=_unique_object)
            # Comparing Python objects directly would equate true with 1 and false with 0.
            matches = json.dumps(actual, sort_keys=True) == json.dumps(expected, sort_keys=True)
        else:
            # update_versions.py updates every server source URL if the README has any.
            readme = path == "Server/README.md"
            expected, count = re.subn(pattern, lambda m: m[1] + version + m[2], before, count=0 if readme else 1)
            matches = (readme or count == 1) and after == expected
        if not matches:
            raise ValueError(f"Expected only the version change to {version} in {path}.")


def check_merge(base: str, head: str, merge: str) -> None:
    if git("show", "-s", "--format=%P", merge).strip() != f"{base} {head}":
        raise ValueError("Release PR base or head changed before merge.")
    if git("rev-parse", f"{merge}^{{tree}}") != git("rev-parse", f"{head}^{{tree}}"):
        raise ValueError("Merged content differs from the verified release PR.")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    branches = commands.add_parser("branches")
    branches.add_argument("candidate")
    branches.add_argument("main", nargs="?")
    bump = commands.add_parser("bump")
    bump.add_argument("candidate")
    bump.add_argument("version")
    merge = commands.add_parser("merge")
    merge.add_argument("base")
    merge.add_argument("head")
    merge.add_argument("merge")
    args = parser.parse_args()
    if args.command == "branches":
        check_branches(args.candidate, args.main)
    elif args.command == "bump":
        check_bump(args.candidate, args.version)
    else:
        check_merge(args.base, args.head, args.merge)


if __name__ == "__main__":
    try:
        main()
    except ValueError as exc:
        sys.exit(f"Release verification failed: {exc}")
