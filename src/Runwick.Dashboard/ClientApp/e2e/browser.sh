#!/usr/bin/env bash
# SP-024 browser runs with playwright-cli: Chromium runs every flow (drill.js too); Firefox and WebKit run the smoke and workflows flows.
# Usage, after `dotnet build samples/Runwick.Dashboard.Host`:
#   RUNWICK_DASH_PG='Host=...;Database=...' e2e/browser.sh [chromium] [firefox] [webkit]
#   RUNWICK_DASH_SQLITE='Data Source=/tmp/rw-dash.db' e2e/browser.sh ...   or   RUNWICK_DASH_REDIS='127.0.0.1:6379' e2e/browser.sh ...
# Set exactly one store variable; the host reads it (each start seeds a fresh application, so one database serves every run).
# RUNWICK_DASH_PORT sets the port (default 5791); DOTNET the dotnet executable (default: dotnet on PATH). Each *.js file is one `playwright-cli run-code` function that returns pass/FAIL lines.
set -uo pipefail
PLAYWRIGHT_CLI_VERSION=0.1.26 # the version these flows were written against
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../../.." && pwd)
dll=$repo/samples/Runwick.Dashboard.Host/bin/Debug/net10.0/Runwick.Dashboard.Host.dll
port=${RUNWICK_DASH_PORT:-5791}
work=$(mktemp -d)
host=
results=()
# The CLI stores named sessions outside the per-run working directory.
session_prefix="rw-$$"
sessions=()

have=$(playwright-cli --version 2>/dev/null)
if [ "$have" != "$PLAYWRIGHT_CLI_VERSION" ]; then
  echo "playwright-cli $PLAYWRIGHT_CLI_VERSION required (found '${have:-none}'): npm i -g @playwright/cli@$PLAYWRIGHT_CLI_VERSION" >&2
  exit 2
fi
if [ -z "${RUNWICK_DASH_PG:-}${RUNWICK_DASH_SQLITE:-}${RUNWICK_DASH_REDIS:-}" ]; then
  echo "set RUNWICK_DASH_PG, RUNWICK_DASH_SQLITE or RUNWICK_DASH_REDIS to the store's connection string" >&2
  exit 2
fi

# The flows name port 5791; copy them with the chosen port.
for f in "$here"/*.js; do sed "s/127\.0\.0\.1:5791/127.0.0.1:$port/g" "$f" > "$work/$(basename "$f")"; done

start_host() {
  RUNWICK_DASH_PORT=$port "${DOTNET:-dotnet}" "$dll" "$@" > "$work/host.log" 2>&1 &
  host=$!
  for _ in $(seq 1200); do
    kill -0 "$host" 2>/dev/null || break
    grep -q '^ready' "$work/host.log" 2>/dev/null && return
    sleep 0.1
  done
  echo "host did not start:" >&2
  cat "$work/host.log" >&2
  exit 2
}
stop_host() { if [ -n "$host" ]; then kill "$host" 2>/dev/null; wait "$host" 2>/dev/null; host=; fi; }
cleanup() { stop_host; for s in "${sessions[@]}"; do (cd "$work" && playwright-cli -s="$s" close >/dev/null 2>&1); done; rm -rf "$work"; }
trap cleanup EXIT

open_session() { # session browserName
  local launch='{}'
  [ "$2" = chromium ] && launch='{"channel":"chromium"}' # the full build in new headless mode
  printf '{"browser":{"browserName":"%s","launchOptions":%s}}' "$2" "$launch" > "$work/$1.json"
  sessions+=("$session_prefix-$1")
  (cd "$work" && playwright-cli -s="$session_prefix-$1" open --config="$work/$1.json" > "$work/$1.out" 2>&1) && ! grep -q '^### Error' "$work/$1.out"
}
check_host() {
  if ! kill -0 "$host" 2>/dev/null; then
    echo "host exited $1:" >&2
    tail -n 40 "$work/host.log" >&2
    exit 2
  fi
}
run() { # session file
  local out
  local -a lines=()
  check_host "before $2"
  out=$(cd "$work" && playwright-cli -s="$session_prefix-$1" --raw run-code --filename="$work/$2" 2>&1)
  check_host "during $2"
  if [[ $out == \[* ]]; then
    if ! out=$(node -e 'const rows = JSON.parse(process.argv[1]); if (!Array.isArray(rows) || !rows.length || rows.some(l => typeof l !== "string" || !/^(pass|FAIL)  /.test(l))) process.exit(1); for (const l of rows) console.log(l)' "$out"); then
      results+=("FAIL  $1 $2: missing or malformed browser results")
      return
    fi
    mapfile -t lines <<< "$out"
    results+=("${lines[@]}")
  else
    results+=("FAIL  $1 $2: ${out%%$'\n'*}")
    if [[ $out == '### Error'* ]]; then
      head -n 6 <<< "$out" >&2
    fi
  fi
}

browsers=("$@")
[ $# -eq 0 ] && browsers=(chromium firefox webkit)
start_host
for browser in "${browsers[@]}"; do
  if ! open_session "$browser" "$browser"; then
    results+=("FAIL  $browser: did not launch: $(grep -m1 -oE 'Host system is missing dependencies[^║]*|Executable doesn.t exist[^ ]*|Browser .* is not installed[^;]*' "$work/$browser.out" || echo 'see playwright-cli open output')")
    continue
  fi
  if [ "$browser" = chromium ]; then
    run chromium full.js
    stop_host
    RUNWICK_DASH_WORKFLOWS=1 start_host # the demo.order workflow is registered only when asked for
    run chromium workflows.js
    if [ "${RUNWICK_DASH_SCALE:-0}" = 1 ]; then run chromium scale.js; fi
    stop_host
    RUNWICK_DASH_WORKFLOWS=1 RUNWICK_DASH_USAGE=0 start_host # operator drill without resource measurements
    run chromium drill.js
    stop_host
    start_host --build v2 # stands in for a deploy
    run chromium upgrade.js
    if open_session viewer chromium; then run viewer viewer.js; else results+=("FAIL  viewer: did not launch"); fi
    stop_host
    start_host # fresh data for the smoke runs
  else
    run "$browser" smoke.js
    stop_host
    RUNWICK_DASH_WORKFLOWS=1 start_host
    run "$browser" workflows.js
    if [ "${RUNWICK_DASH_SCALE:-0}" = 1 ]; then run "$browser" scale.js; fi
    stop_host
    start_host
  fi
done

printf '%s\n' "${results[@]}"
! printf '%s\n' "${results[@]}" | grep -q '^FAIL'
