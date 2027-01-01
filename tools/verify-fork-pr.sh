#!/usr/bin/env bash
# Run from a trusted checkout. Never invoke this from a fork-triggered workflow.
set -euo pipefail

die() { echo "error: $*" >&2; exit 1; }
usage="Usage: tools/verify-fork-pr.sh PR [--dry-run | --reviewed FULL_HEAD_SHA]"
[[ ${1:-} != --help ]] || { echo "$usage"; exit 0; }
[[ ${1:-} =~ ^[1-9][0-9]*$ ]] || die "$usage"
pr=$1
case "$#:${2:-}" in
  1:|2:--dry-run|3:--reviewed) ;;
  *) die "$usage" ;;
esac

export GH_HOST=github.com
repo=CoplayDev/unity-mcp
remote="https://github.com/$repo.git"
api() { gh api "repos/$repo/$1" "${@:2}"; }

# Only accept the PR's GitHub-reported commit. Never execute or check out its files.
candidate() {
  api "pulls/$pr" | jq -er --arg repo "$repo" '
    select(.state == "open" and .head.repo.fork and .head.repo.full_name != $repo
           and (.base.ref == "beta" or .base.ref == "main"))
    | [.head.sha, .base.ref] | @tsv'
}

snapshot=$(candidate) || die "Expected an open fork PR to beta or main."
read -r sha base <<< "$snapshot"
[[ $sha =~ ^[0-9a-f]{40}$ ]] || die "Missing PR head SHA."
echo "https://github.com/$repo/pull/$pr/files  ($base, $sha)"
if [[ ${2:-} != --dry-run ]]; then
  reviewed=${3:-}
  if [[ $# == 1 && -t 0 ]]; then
    echo "These jobs expose Unity credentials to the code you trust."
    read -r -p "Enter the full SHA you reviewed, or press Enter to abort: " reviewed
  fi
  [[ $reviewed == "$sha" ]] || die "Pass --reviewed with the exact SHA you reviewed."
fi

# A dispatch uses the workflow at the tag. Check against the live target, since
# the base SHA in a long-lived PR's metadata can lag behind the branch tip.
tip=$(api "git/ref/heads/$base" --jq .object.sha)
git fetch --quiet --no-tags --no-write-fetch-head "$remote" "$tip" "$sha"
git diff --quiet "$tip" "$sha" -- ':(top).github/workflows' ':(top)tools/unity-versions.json' ||
  die "Workflow or Unity matrix differs from $base. Review CI changes separately or sync the PR."
unity_jobs=$(git show "$tip:tools/unity-versions.json" | jq -ce '
  [.versions[].id | "Test in editmode on Unity " + .] | select(length > 0)')
[[ ${2:-} != --dry-run ]] || { echo "Dry run only. Would dispatch Unity Tests and E2E Bridge."; exit 0; }

# A temporary lightweight tag avoids duplicate push jobs (branch-only triggers).
tag="ci-verify-pr-$pr-${sha:0:12}-$$-$RANDOM"
ref="refs/tags/$tag"
remote_tag() { git ls-remote --refs "$remote" "$ref"; }
cleanup() {
  local status=$? current
  if [[ $status != 0 ]]; then
    current=$(remote_tag) || die "Could not check $ref. Inspect the remote tag."
    [[ -n $current ]] || return 0
  fi
  # Compare-and-delete. Never remove a ref someone else has since moved.
  git -c credential.helper= -c 'credential.helper=!gh auth git-credential' push \
    --quiet --no-follow-tags --force-with-lease="$ref:$sha" "$remote" ":$ref" ||
    die "Could not remove $ref. Inspect the remote tag before cleaning it up."
  if [[ $status == 0 ]]; then
    echo "Verified #$pr at $sha. Check that SHA again when merging."
  fi
}
check_head() {
  local current
  current=$(candidate) && [[ $current == "$snapshot" ]] || die "PR changed or unavailable. Check the reviewed SHA."
}
check_head
existing=$(remote_tag)
[[ -z $existing ]] || die "Refusing to reuse $ref."
# GitHub may create the tag even if the response never reaches gh.
echo "Creating $ref at $sha"
trap cleanup EXIT
trap 'exit 130' INT TERM HUP
api git/refs -f "ref=$ref" -f "sha=$sha" --silent

dispatch() {
  api "actions/workflows/$1.yml/dispatches" -H 'X-GitHub-Api-Version: 2026-03-10' -f "ref=$tag" |
    jq -er '.workflow_run_id | numbers'
}
unity=$(dispatch unity-tests)
echo "Unity Tests  https://github.com/$repo/actions/runs/$unity"
bridge=$(dispatch e2e-bridge)
echo "E2E Bridge   https://github.com/$repo/actions/runs/$bridge"

# A green workflow can contain only a license check and a skipped test job.
deadline=$((SECONDS + 3600))
failed=0
check_run() {
  local id=$1 expected=$2 run jobs
  while :; do
    run=$(api "actions/runs/$id")
    jq -e --arg sha "$sha" '.head_sha == $sha and .event == "workflow_dispatch"' <<< "$run" >/dev/null ||
      die "Run $id is not a dispatch for $sha."
    [[ $(jq -r .status <<< "$run") == completed ]] && break
    (( SECONDS < deadline )) || die "Timed out waiting for run $id."
    sleep 20
  done
  jobs=$(api "actions/runs/$id/jobs?per_page=100")
  jq -r '.jobs[] | "  \(.name)  \(.conclusion)"' <<< "$jobs"
  if [[ $(jq -r .conclusion <<< "$run") != success ]] ||
    ! jq -e --argjson expected "$expected" '
      ($expected - [.jobs[] | select(.conclusion == "success") | .name]) == []
    ' <<< "$jobs" >/dev/null; then
    echo "Run $id failed or required tests were missing or skipped." >&2
    failed=1
  fi
}
check_run "$unity" "$unity_jobs"
check_run "$bridge" '["e2e-bridge"]'
check_head
exit "$failed"
