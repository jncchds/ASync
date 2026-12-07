# Helpers shared by the smoke-*.sh scripts. Source it from the repository root after `set -euo pipefail`:
#   source scripts/lib/smoke-common.sh
# Bash 3.2 and BSD tools (the iOS scripts run on macOS). Each script sets $server and $token for `api`, defines `ctl` (its app's
# automation channel) for `state`/`has`/`wait_state`/`folder_json`, and may set $relogin to a login body for long runs.
# shellcheck shell=bash

failures=0

pass() { printf '  \033[32m✓\033[0m %s\n' "$1"; }
# fail WHAT [DETAIL]: counts a failure; DETAIL is printed indented below it.
fail() { printf '  \033[31m✗\033[0m %s\n' "$1"; [[ -n "${2:-}" ]] && printf '%s\n' "$2" | sed 's/^/      /'; failures=$((failures + 1)); }
note() { printf '  \033[33m·\033[0m %s\n' "$1"; }
# check WHAT COMMAND…: passes when the command succeeds.
check() { local what="$1"; shift; if "$@" >/dev/null 2>&1; then pass "$what"; else fail "$what"; fi; }
section() { printf '\n\033[1m── %s\033[0m\n' "$1"; }
need() { command -v "$1" >/dev/null || { echo "error: $1 not found" >&2; exit 2; }; }

# wait_for SECONDS COMMAND…: retries every half second until the command succeeds.
wait_for() {
  local seconds="$1"; shift
  for _ in $(seq 1 $((seconds * 2))); do "$@" >/dev/null 2>&1 && return 0; sleep 0.5; done
  return 1
}

# api METHOD PATH [JSON]: the server's REST API as the signed-in person. With $relogin set, signs in again every 10 minutes
# (an access token lasts 15).
api() {
  if [[ -n "${relogin:-}" && -n "${token:-}" && $((SECONDS - ${token_at:-0})) -gt 600 ]]; then
    token=$(curl -fsS -X POST "$server/api/auth/login" -H "Content-Type: application/json" --data "$relogin" | jq -r .accessToken)
    token_at=$SECONDS
  fi
  local args=(-fsS -X "$1" "$server$2" -H "Content-Type: application/json")
  [[ -n "${token:-}" ]] && args+=(-H "Authorization: Bearer $token")
  [[ -n "${3:-}" ]] && args+=(--data "$3")
  curl "${args[@]}"
}

# server_has FOLDER NAME: the folder's storage root holds NAME.
server_has() { api GET "/api/folders/$1/files" | jq -e --arg n "$2" '.entries | any(.name == $n)'; }

# The app's state over its automation channel (`ctl`, defined by the script).
state() { ctl state; }
has() { state | jq -e "$1" >/dev/null; }
wait_state() { wait_for "${2:-30}" has "$1"; }
folder_json() { state | jq -c --arg n "$1" '.folders[] | select(.name == $n)'; }
