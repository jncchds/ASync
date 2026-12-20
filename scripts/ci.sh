#!/usr/bin/env bash
# Runs the tests on GitHub instead of this machine: pushes the current commit to a ci/ branch, waits for its runs and prints
# what failed. Work has to be committed first; nothing is published, and main is not touched.
#
#   scripts/ci.sh <task>                  what the change affects, and the packages a release would use: about 10 minutes, or
#                                         more than an hour when the phone apps have to be built and tested again
#   scripts/ci.sh <task> --only test      just that, as a quick try: test, e2e, desktop, packages, apk, android (the emulator), ios (the simulator);
#                                         several joined with "-", e.g. test-e2e. It leaves no proof, so a release needs a full run
#   scripts/ci.sh <task> --no-wait        only pushes
#   scripts/ci.sh <task> --done           deletes the task's ci/ branches on GitHub (after the merge)
#
# A newer push to the same branch cancels its older run. Exit code: 0 when every run passed. Needs gh, signed in.
set -euo pipefail
cd "$(dirname "$0")/.."

usage() { sed -n '2,14p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
task="${1:-}"
[[ "$task" =~ ^[a-zA-Z0-9._-]+$ && "$task" != -* ]] || usage
shift
only="" wait=1 done=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --only) only="${2:?--only needs a name}"; shift 2 ;;
    --no-wait) wait=0; shift ;;
    --done) done=1; shift ;;
    *) usage ;;
  esac
done
[[ "$task" != *-only-* ]] || { echo "error: use --only instead of naming the branch yourself" >&2; exit 2; }

if [[ $done == 1 ]]; then
  branches=$(git ls-remote --heads origin "refs/heads/ci/$task" "refs/heads/ci/$task-only-*" | sed 's|.*refs/heads/||')
  [[ -n "$branches" ]] || { echo "No ci/ branch of $task on GitHub."; exit 0; }
  # shellcheck disable=SC2086 # one word per branch
  git push -q origin --delete $branches
  echo "Deleted: ${branches//$'\n'/, }"
  exit 0
fi

[[ -z "$(git status --porcelain)" ]] || { echo "error: commit your changes first; GitHub tests the commit" >&2; git status --short >&2; exit 2; }
branch="ci/$task${only:+-only-$only}"
sha=$(git rev-parse HEAD)
before=$(git ls-remote --heads origin "refs/heads/$branch" | cut -f1)
# Only ever its own ci/ branch, so replacing what is there (after a rebase or an amended commit) is fine.
[[ "$before" == "$sha" ]] || git push -q --force origin "$sha:refs/heads/$branch"
echo "$branch at ${sha:0:7}"
[[ $wait == 1 ]] || exit 0

runs() { gh run list --branch "$branch" --commit "$sha" --json databaseId,workflowName,status,conclusion,url "$@"; }
for _ in $(seq 1 12); do
  [[ "$(runs -q length)" -gt 0 ]] && break
  sleep 5
done
if [[ "$(runs -q length)" -eq 0 ]]; then
  # The workflow's paths-ignore. GitHub also sees "nothing changed" in a new branch whose commits are on another branch already.
  if git fetch -q origin main && [[ -n "$(git diff --name-only origin/main...HEAD -- ':!*.md' ':!docs')" ]]; then
    echo "error: no run started, so NOTHING WAS TESTED: GitHub starts none for commits another branch had first. Add a commit and run this before pushing it elsewhere." >&2
    exit 1
  fi
  echo "No run started: only documentation changed."
  exit 0
fi
runs -q '.[] | "\(.workflowName): \(.url)"'
while [[ "$(runs -q 'map(select(.status != "completed")) | length')" -gt 0 ]]; do sleep 20; done

status=0
while IFS=$'\t' read -r id name conclusion; do
  echo "$name: $conclusion"
  [[ "$conclusion" == success || "$conclusion" == skipped ]] && continue
  status=1
  gh run view "$id" --json jobs -q '.jobs[] | select(.conclusion != "success" and .conclusion != "skipped") | "  \(.name): \(.conclusion)  (\([.steps[] | select(.conclusion == "failure") | .name] | join(", ")))"'
  gh run view "$id" --log-failed 2>/dev/null | cut -f3- | sed -E 's/^\S+Z /    /' | grep -E '##\[error\]|FAIL|error [A-Z]+[0-9]+|✗|\[FAIL\]|Assert|Exception' | cut -c1-240 | head -40 || true
  echo "  all of it: gh run view $id --log-failed"
done < <(runs -q '.[] | [.databaseId, .workflowName, .conclusion] | @tsv')
exit $status
