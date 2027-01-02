#!/usr/bin/env bash
# SP-030 smoke test: install the packed Runwick and Runwick.Sqlite packages from artifacts/packages into a new console
# project (outside the repo, with an empty NuGet cache so nothing comes from an earlier build), then dispatch 5 jobs to a
# temporary SQLite file and run them on an in-process worker. The job and wiring are the ones in docs/guide/getting-started.md.
# Usage: eng/smoke-package-install.sh [linux-x64|win-x64]   (default linux-x64; win-x64 runs from Git Bash on Windows)
# Needs the packages first: eng/check-release.sh (or `dotnet pack <each src project> -c Release -o artifacts/packages`).
# WF23 and WF43 (a packed workflow consumer per store): see the block below, `eng/smoke-package-install.sh wf23 <store|all>`.
set -euo pipefail
cd "$(dirname "$0")/.."

if [[ ${1:-} == wf23 || ${1:-} == wf43 ]]; then
# ---------------------------------------------------------------------------------------------------------------------------------
# WF23 and WF43 (Workflows B8, docs/plans/durable-workflows-test-plan.md): a packed workflow consumer, per store.
#   eng/smoke-package-install.sh wf23 <postgres|sqlite|redis|all> [evidence-dir]   (default docs/reports/evidence/wf23)
#   eng/wf43.sh <store|all> [evidence-dir] runs the same with the WF43 egress, telemetry and Cloud checks.
# Setup (with network): eng/check-package-graph.sh and eng/check-release.sh pack every src project into artifacts/packages
# (RUNWICK_PACKAGE_DIR selects a new absolute directory, SKIP_PACK=1 reuses a feed).
# A clean consumer (eng/evidence/Consumer.cs + the sample's OrderFulfilment.cs, PackageReference only,
# empty NuGet cache) is published; the single-file CLI is published by eng/smoke-cli-publish.sh. WF23 also runs the workflow
# sample's own Program.cs from the packages and checks the packaged Grafana and Prometheus files.
# Per store: the consumer runs inside the network namespace of a `--network none` container (the store itself; busybox for SQLite),
# so only loopback exists. Checks: webhook signal, run completion, CLI list/get/stats/compare/attribute filter/analyze, a viewer
# refused, dashboard sign-in, workflows/compare/run pages and the run analysis, assets equal to the package's prebuilt dist and no
# Node; WF23 then runs the consumer once with no exporters and no workflow registration (ordinary jobs only).
# Needs root (nsenter), docker with postgres:18, redis:8.2 and busybox:musl, jq, curl, unzip, python3; WF43 also strace.
# Writes <evidence-dir>/<store>/log.txt and summary.md (and setup-log.txt). Exit code 0 only if every check passed. ~3-6 min to
# pack, then ~2-4 min per store.
mode=$1
source eng/evidence/wf43-settled.sh
source eng/evidence/wf43-stock-dashboard.sh
source eng/evidence/wf43-named-stop.sh
profile=${WF43_CUT:-checkpoint}
exporter=${WF43_EXPORTER-local}
usage=${WF43_USAGE-on}
timer_race=${WF43_TIMER_RACE-off}
group_restart=${WF43_GROUP_RESTART-off}
case "$mode:$group_restart" in wf43:on|*:off) ;; *) echo "invalid group restart profile" >&2; exit 2 ;; esac
case "$mode:$timer_race" in wf43:on|*:off) ;; *) echo "invalid timer race profile" >&2; exit 2 ;; esac
case "$usage" in on|off) ;; *) echo "unknown WF43_USAGE: $usage" >&2; exit 2 ;; esac
case "$exporter" in local|off) ;; *) echo "unknown WF43_EXPORTER: $exporter" >&2; exit 2 ;; esac
case "$profile" in checkpoint|before|nonidempotent) ;; *) echo "unknown WF43_CUT: $profile" >&2; exit 2 ;; esac
stores=${2:?usage: eng/smoke-package-install.sh $1 <postgres|sqlite|redis|all> [evidence-dir]}
[ "$stores" = all ] && stores="postgres sqlite redis"
evid=${3:-docs/reports/evidence/$mode}
export PATH="$HOME/.dotnet:$PATH" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)
feed=${RUNWICK_PACKAGE_DIR:-"$PWD/artifacts/packages"}
sdk=$(sed -n 's|.*"version": *"\([^"]*\)".*|\1|p' global.json | head -1)
work=$(mktemp -d)
holder="" hostpid="" otlppid="" NS=() tracer=() run="" dir="" store="" conn=""
base=http://127.0.0.1:5800
api=$base/api/runwick
clean_path="$HOME/.dotnet:/usr/local/bin:/usr/bin:/bin" # the hosts and the CLI get only this, HOME and their own settings (env -i)
cleanup_wf() {
  [ -n "$hostpid" ] && kill -9 "$hostpid" 2>/dev/null
  [ -n "$otlppid" ] && kill "$otlppid" 2>/dev/null
  [ -n "$holder" ] && docker rm -f "$holder" >/dev/null 2>&1
  rm -rf "$work"
}
trap cleanup_wf EXIT
mkdir -p "$evid" "$work/home"
log="$evid/setup-log.txt"
: >"$log"
results=()

# check "<what is expected>" command...: runs the command with its output in the log and records PASS or FAIL.
check() {
  local name=$1; shift
  echo "--- $name" >>"$log"
  if "$@" >>"$log" 2>&1; then results+=("PASS $name"); echo "PASS $name"; else results+=("FAIL $name"); echo "FAIL $name"; fi
}

feed_config() { # $1: a project directory. Pins the SDK; Runwick* comes only from the local feed, everything else from nuget.org.
  cat >"$1/global.json" <<EOF
{ "sdk": { "version": "$sdk", "rollForward": "disable" } }
EOF
  cat >"$1/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Runwick*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
}

packaged_ops() { # the Grafana and Prometheus files ship in Runwick.OpenTelemetry, equal to ops/, and land in the restored package
  local nupkg="$feed/Runwick.OpenTelemetry.$version.nupkg" restored="$work/nuget/runwick.opentelemetry/$version/content"
  unzip -l "$nupkg" | grep -E 'content/(grafana|prometheus)/' || return 1
  cmp "$restored/grafana/runwick-overview.json" ops/grafana/runwick-overview.json && cmp "$restored/prometheus/runwick-alerts.yml" ops/prometheus/runwick-alerts.yml
}

sample_runs() { # samples/Runwick.Samples.Workflows as its README says: its two files in a console project on the packages
  local out
  out=$(cd "$work/sample" && NUGET_PACKAGES="$work/nuget" dotnet run -c Release --nologo -v quiet 2>&1) || { echo "$out"; return 1; }
  echo "$out"
  grep -q '^Completed: shipped' <<<"$out" && grep -q 'payment provider saw 1 charge' <<<"$out"
}

inns() { "${NS[@]}" "$@"; } # run a command inside the store container's network namespace (loopback only)

no_route() { # no default route, and a connection to a public address fails
  inns ip -o addr
  inns ip route show default | grep -q . && return 1
  ! inns curl -sS -m 5 -o /dev/null http://1.1.1.1/
}

hook() { # $1: the secret. POSTs the approval to the application's own webhook; prints the body and the status code
  inns curl -sS -X POST "$base/hooks/approval" -H "X-Hook-Secret: $1" -H "X-Drop-Reply: ${2:-0}" -H 'Content-Type: application/json' \
    -d "{\"runId\":\"$run\",\"approved\":true,\"by\":\"alice\",\"messageId\":\"approve-$run\"}" -w '\n%{http_code}\n'
}
hook_refused() { hook wrong-secret | tail -1 | grep -qx 401; }
hook_signal() { local out; out=$(hook local-hook-secret); echo "$out"; [ "$(tail -1 <<<"$out")" = 200 ] && grep -q '"disposition":"Accepted"' <<<"$out"; }
hook_duplicate() { local out; out=$(hook local-hook-secret); echo "$out"; [ "$(tail -1 <<<"$out")" = 200 ] && grep -q '"disposition":"Duplicate"' <<<"$out"; }
lost_approval() {
  local rc=0
  hook local-hook-secret 1 || rc=$?
  # curl: empty response or connection reset. An unrelated connection
  # failure cannot prove a lost acknowledgment.
  [[ $rc = 52 || $rc = 56 ]] && grep -Fxq "Dropped accepted approval $run" "$dir/host.txt" && hook_duplicate
}

cli() { # cli <user> <args...>: the single-file CLI as that user (Bearer token-for-<user>); the agent envelope on stdout, kept as cli-*.json
  local user=$1; shift
  local name t=()
  # A fast local CLI can exhaust the admin's 30 mutations/minute during
  # the operator drill. Pace writes, including receipt replays, without
  # changing the host limits or retrying any refused command.
  if [ "$mode" = wf43 ] && [ "$user" = admin ] && [[ " $* " == *" --command-id "* ]]; then
    sleep 2
  fi
  # Retain both calls of a replay, including the first call's network trace.
  name=$(mktemp "$dir/cli-$(tr -c 'a-zA-Z0-9=.-' '_' <<<"$user $*" | cut -c1-90)-XXXXXX.json") || return 1
  name=${name##*/}
  [ "$mode" = wf43 ] && t=(strace -f -qq --seccomp-bpf -e trace=connect,sendto,sendmsg -o "$dir/strace-$name.txt")
  echo "\$ runwick --agent --url $api $* (as $user)" >&2
  inns env -i PATH="$clean_path" HOME="$work/home" RUNWICK_CONFIG="$work/home/runwick-cli.json" RUNWICK_SECRET="token-for-$user" \
    "${t[@]}" "$work/cli/Runwick.Cli" --agent --url "$api" "$@" | tee "$dir/$name"
}
cli_control() {
  local action=$1 position revision generation command first replay user=admin
  if [ "$action" = supply-result ]; then user=controller; fi
  shift
  local -a args
  position=$(cli "$user" workflows get "$run") || return 1
  revision=$(jq -er '.result.run.revision' <<<"$position") || return 1
  generation=$(jq -er '.result.run.generation' <<<"$position") || return 1
  command=$(cat /proc/sys/kernel/random/uuid) || return 1
  args=(workflows "$action" "$run" "$@" --expected-revision "$revision" --expected-generation "$generation" --command-id "$command" --reason "packed drill")
  if [ "$action" = supply-result ]; then
    local body rc=0
    body=$(jq -cn --arg id "$command" --argjson rev "$revision" --argjson gen "$generation" --slurpfile value "$work/ticket.json" \
      '{commandId:$id,expectedRevision:$rev,expectedGeneration:$gen,value:$value[0],reason:"packed drill"}') || return 1
    inns curl -sS -H 'Authorization: Bearer token-for-controller' -H 'X-Drop-Reply: 1' -H 'Content-Type: application/json' \
      -d "$body" "$api/v1/workflows/$run/steps/$1/supply-result" -o "$work/dropped.json" || rc=$?
    [[ $rc = 52 || $rc = 56 ]] && [ ! -s "$work/dropped.json" ] || return 1
    first=$(sed -n 's/^Dropped supply receipt //p' "$dir/host.txt" | jq -se --arg run "$run" \
      'select(length == 1 and .[0].runId == $run) | .[0]') || return 1
  else
    first=$(cli "$user" "${args[@]}" | jq -ce 'select(.ok) | .result') || return 1
  fi
  replay=$(cli "$user" "${args[@]}") || return 1
  jq -e --arg id "$command" --argjson replay "$replay" '
    .succeeded and .commandId == $id and .replayed == false
    and $replay.ok and $replay.result.replayed == true and ($replay.result == (. + {replayed:true}))
  ' <<<"$first" >/dev/null || return 1
  cli admin workflows history "$run" | jq -e --arg id "$command" '.ok and ([.result.items[] | select(.commandId == $id)] | length) == 1' >/dev/null || return 1
  jq -er '.newRunId // .runId' <<<"$first"
}
cli_branch() {
  local kind=$1 run=$run source branch ship detail inherited
  if [ "$kind" = fork ]; then
    # The original order ships two lines concurrently. A later ordinal can
    # finish first, legitimately blocking a cut through the parallel steps.
    run=$(cli admin workflows start order.fulfil --input - --command-id "$(cat /proc/sys/kernel/random/uuid)" \
      <<< '{"orderId":"b76621ce-e27b-479c-b669-f15a4e191419","amount":27,"lines":[{"sku":"book","quantity":1}],"coolOff":"00:00:01"}' \
      | jq -er '.result.runId') || return 1
    wait_for_kind event && hook_signal && run_completes && hook_duplicate || return 1
    ship=$(cli admin workflows steps "$run" | jq -er '[.result.items[] | select(.name == "ship")] | select(length == 1) | .[0].stepId') || return 1
    branch=$(cli_control fork "$ship" --confirm --business-id packed-fork) || return 1
    inherited=true
  else
    cat >"$work/edit.json" <<'EOF'
{"orderId":"b76621ce-e27b-479c-b669-f15a4e191418","amount":18,"lines":[{"sku":"map","quantity":2}],"coolOff":"00:00:01"}
EOF
    branch=$(cli_control edit-and-rerun --input "@$work/edit.json" --confirm --business-id packed-edit) || return 1
    inherited=false
  fi
  source=$run
  [ "$branch" != "$source" ] || return 1
  cli admin audit list --target-kind workflow --target-id "$source" | jq -e '.ok' || return 1
  # Scope the webhook, status polling and duplicate check to this independent run.
  run=$branch
  for _ in $(seq 30); do
    detail=$(cli admin workflows get "$run") || return 1
    [ "$(jq -r '.result.run.state' <<<"$detail")" = waiting ] && break
    sleep 1
  done
  jq -e --arg source "$source" --arg kind "$kind" '
    .ok and .result.lineage.sourceRunId == $source and .result.lineage.sourceKind == $kind
    and .result.run.state == "waiting" and [.result.openWaits[].eventName] == ["approval"]
  ' <<<"$detail" || return 1
  cli admin workflows steps "$run" | jq -e --argjson inherited "$inherited" '
    .ok and (.result.items | length) == 1 and .result.items[0].name == "charge" and .result.items[0].inherited == $inherited
  ' || return 1
  hook_signal && run_completes && hook_duplicate || return 1
  cli admin workflows steps "$run" | jq -e '
    .ok and ([.result.items[] | select(.name == "ship") | [.state, .inherited]] == [["succeeded", false]])
  ' || return 1
  cli admin workflows get "$source" | jq -e '.ok and .result.run.state == "completed" and .result.run.generation == 1'
}
cli_publication() {
  local run steps publish
  run=$(cli admin workflows start consumer.publication --input - --command-id "$(cat /proc/sys/kernel/random/uuid)" \
    <<< '{}' | jq -er '.result.runId') || return 1
  run_completes || return 1
  steps=$(cli admin workflows steps "$run" | jq -ec '[.result.items[] | {name,stepId}] |
    select(map(.name) == ["prepare","publish","notify"])') || return 1
  publish=$(jq -er '.[1].stepId' <<<"$steps") || return 1
  cli admin workflows rerun-preview "$run" "$publish" | jq -e --argjson steps "$steps" '
    .ok and .result.generation == 1 and .result.blockers == [] and .result.inherited == [$steps[0].stepId]
    and (.result.invalidated | sort) == ([$steps[1,2].stepId] | sort)' || return 1
  cli_control rerun "$publish" --confirm || return 1
  for _ in {1..300}; do grep -qx 'Publication held' "$dir/host.txt" && break; sleep 0.1; done
  grep -qx 'Publication held' "$dir/host.txt" && [ "$(sort -u "$dir/publication.keys" | wc -l)" = 2 ] || return 1
  cli_control cancel --confirm || return 1
  cli admin workflows get "$run" | jq -e '.ok and .result.run.generation == 2 and .result.run.state == "running"' || return 1
  touch "$dir/publication.keys.release" || return 1
  wait_for_state "$run" cancelled || return 1
  cli admin workflows get "$run" | jq -e '.ok and .result.run.cleanupState == "completed"' || return 1
  cli admin workflows steps "$run" --step "$publish" | jq -e '
    .ok and .result.step.generation == 2 and .result.step.state == "succeeded" and (.result.attempts | length) == 1
    and [.result.superseded[] | [.generation,.state,.attempts]] == [[1,"succeeded",1]]' || return 1
  cli admin workflows steps "$run" | jq -e '
    .ok and ([.result.items[] | [.name,.kind,.state]] | sort) ==
    [["prepare","step","succeeded"],["publish","step","succeeded"],["withdraw","cleanup","succeeded"]]' || return 1
  [ "$(wc -l <"$dir/publication.keys")" = 2 ] && diff -u <(grep '^Publication ' "$dir/host.txt") - <<'EOF'
Publication prepared
Publication notification
Publication held
Publication drained
Publication cleanup Cancelled
EOF
}
cli_held() {
  cli admin workflows get "$run" | order_reply held || return 1
  python3 eng/evidence/wf43-order.py "$store" "$holder" "$work/sqlite.db" "$run" --held
}
wait_for_kind() {
  local detail
  for _ in $(seq 30); do
    detail=$(cli admin workflows get "$run") || return 1
    if jq -e --arg kind "$1" '.ok and .result.run.state == "waiting" and any(.result.openWaits[]; .kind == $kind)' <<<"$detail" >/dev/null; then
      jq -er --arg kind "$1" '.result.openWaits[] | select(.kind == $kind) | .waitId' <<<"$detail"
      return
    fi
    sleep 1
  done
  return 1
}
dashboard_csrf() {
  sed -n 's/.*<meta name="runwick-csrf" content="\([^"]*\)">.*/\1/p' "$1"
}
dashboard_start() {
  local csrf command response location first="" attempt
  csrf=$(dashboard_csrf "$dir/page.html")
  [ -n "$csrf" ] || return 1
  command=$(cat /proc/sys/kernel/random/uuid) || return 1
  for attempt in 1 2; do
    response=$(inns curl -sS -b "$(jar)" -c "$(jar)" -o /dev/null -w '%{http_code} %{redirect_url}' \
      -H "X-Runwick-Csrf: $csrf" -H "X-Runwick-Command-Id: $command" \
      -H 'X-Inertia: true' -H "X-Inertia-Version: $(page_field version)" -H 'Content-Type: application/json' \
      --data-binary "{\"name\":\"consumer.release\",\"version\":1,\"input\":$1}" "$base/runwick/workflows:start") || return 1
    location=${response#"303 $base/runwick/workflows/"}
    [ "$location" != "$response" ] || return 1
    if [ "$attempt" = 1 ]; then first=$location; else [ "$first" = "$location" ] || return 1; fi
  done
  local run=$first
  has_order_id && echo "$run"
}
start_release() {
  local run input='{"until":"2099-01-01T00:00:00+02:00","privateNote":"packed-note-71f4"}'
  if [ "${2:-cli}" = dashboard ]; then
    run=$(dashboard_start "$input") || return 1
  else
    local address=()
    if [ "${2:-cli}" = stock ]; then address=(--business-id packed-stock); fi
    run=$(cli admin workflows start consumer.release "${address[@]}" --input - --command-id "$(cat /proc/sys/kernel/random/uuid)" \
      <<< "$input" | jq -er '.result.runId') || return 1
  fi
  wait_for_kind any >/dev/null || return 1
  if [ "${2:-cli}" = stop ]; then echo "$run"; return; fi
  cli admin workflows signal --run "$run" --event manual --message-id route --payload - --command-id "$(cat /proc/sys/kernel/random/uuid)" \
    <<< "$1" | jq -e '.ok and .result.disposition == "accepted"' >/dev/null || return 1
  echo "$run"
}
stock_refusals() {
  # Reuse the CLI's eventual message ID. Refusals must neither advance the
  # partial group nor reserve the ID needed for the corrected delivery.
  local url="$api/v1/workflows/$run" before body
  before=$(inns curl -fsS -H 'Authorization: Bearer token-for-admin' "$url") || return 1
  body=$(jq -cse --arg run "$run" '
    select(length == 1) | .[0]
    | [.openWaits[] | select(.kind == "member" and .eventName == "stock")] as $stock
    | select(.run.runId == $run and .run.state == "waiting" and .run.revision > 0
      and (.openWaits | length) == 2 and ($stock | length) == 1
      and any(.openWaits[]; .kind == "all" and .received == 1 and .members == 2))
    | {eventName:"stock", messageId:"inventory", payload:7,
       waitId:$stock[0].waitId, expectedRevision:.run.revision}
    | select((.waitId | type) == "string" and (.waitId | length) > 0)' <<<"$before") || return 1
  printf '%s\n' "$before" >"$dir/stock-before.json" || return 1
  inns curl -fsS -H 'Authorization: Bearer token-for-admin' -H 'Content-Type: application/json' \
    --data-binary '{"name":"consumer.release","businessId":"packed-stock"}' \
    "$api/v1/workflows:lookup" >"$dir/stock-lookup.json" || return 1
  jq -se --arg run "$run" 'length == 1 and (.[0].items | map(.runId)) == [$run]' \
    "$dir/stock-lookup.json" || return 1
  stock_route_refusals run "$url" "$body" && stock_route_refusals business "$url" "$body"
}
stock_route_refusals() {
  local route=$1 url=$2 body=$3 after attempt who expected code status file target
  target="$url/signal"
  if [ "$route" = business ]; then
    target="$api/v1/workflows:signal"
    body=$(jq -ce '. + {name:"consumer.release",businessId:"packed-stock"}' <<<"$body") || return 1
  fi
  while read -r attempt who expected code; do
    file="$dir/stock-$route-$attempt"
    jq -ce --arg attempt "$attempt" '
      if $attempt == "stale" then .expectedRevision -= 1
      elif $attempt == "invalid" then .payload = {"private":"invalid-stock-71f4"}
      else . end' <<<"$body" >"$file.request.json" || return 1
    if [ "$who" = admin ]; then sleep 2; fi
    status=$(inns curl -sS -H "Authorization: Bearer token-for-$who" -H 'Content-Type: application/json' \
      --data-binary "@$file.request.json" -o "$file.response.json" -w '%{http_code}' "$target") || return 1
    echo "$route $attempt $who $status" >>"$dir/stock-status.txt" || return 1
    [ "$status" = "$expected" ] && jq -se --arg code "$code" '
      length == 1 and .[0].code == $code and (tostring | test("packed-note-71f4|invalid-stock-71f4") | not)
    ' "$file.response.json" || return 1
    after=$(inns curl -fsS -H 'Authorization: Bearer token-for-admin' "$url") || return 1
    printf '%s\n' "$after" >"$file.after.json" || return 1
    jq -se 'def snapshot: [.run.runId, .run.state, .run.revision, (.openWaits | sort_by(.waitId))];
      length == 2 and (.[0] | snapshot) == (.[1] | snapshot)' \
      "$dir/stock-before.json" "$file.after.json" || return 1
  done <<'CASES'
reader reader 403 forbidden
hidden elsewhere 404 workflow_not_found
stale admin 409 stale_wait
invalid admin 400 workflow_signal_type_mismatch
CASES
}
restart_partial_group() {
  local target rc=0 stopped
  stopped=$(start_release 7 stop) && arm_named_stop "$stopped" || return 1
  inns curl -fsS -H 'Authorization: Bearer token-for-admin' "$api/v1/workflows/$run" >"$dir/group-cut.json" || return 1
  jq -se --arg run "$run" 'length == 1 and (.[0] | .run.runId == $run and .run.state == "waiting"
    and (.openWaits | length) == 2 and any(.openWaits[]; .kind == "all" and .received == 1 and .members == 2)
    and any(.openWaits[]; .kind == "member" and .eventName == "stock"))' "$dir/group-cut.json" || return 1

  # strace is the direct child; only stop its one verified consumer.
  target=$(pgrep -P "$hostpid" -x dotnet) || return 1
  [[ $target =~ ^[0-9]+$ ]] && grep -Fxzq "$work/consumer/out/Consumer.dll" "/proc/$target/cmdline" || return 1
  kill -KILL "$target" || return 1
  wait "$hostpid" || rc=$?
  hostpid=""
  echo "$rc" >"$dir/group-cut.exit" || return 1
  [ "$rc" = 137 ] || return 1

  tracer[-1]="$dir/strace-group-host.txt"
  "${NS[@]}" env -i "${envs[@]}" RW_RESUME_GROUP="$run" "${tracer[@]}" \
    dotnet "$work/consumer/out/Consumer.dll" >>"$dir/host.txt" 2>&1 &
  hostpid=$!
  for _ in {1..120}; do
    grep -Fxq "RESUMED GROUP $run" "$dir/host.txt" && break
    kill -0 "$hostpid" 2>/dev/null || return 1
    sleep 1
  done
  grep -Fxq "RESUMED GROUP $run" "$dir/host.txt" || return 1
  inns curl -fsS -H 'Authorization: Bearer token-for-admin' "$api/v1/workflows/$run" >"$dir/group-resumed.json" || return 1
  jq -se 'def snapshot: [.run, (.openWaits | sort_by(.waitId))];
    length == 2 and (.[0] | snapshot) == (.[1] | snapshot)' "$dir/group-cut.json" "$dir/group-resumed.json" || return 1
  hook local-hook-secret >"$dir/group-duplicate.txt" || return 1
  [ "$(tail -1 "$dir/group-duplicate.txt")" = 200 ] &&
    sed '$d' "$dir/group-duplicate.txt" | jq -se 'length == 1 and .[0].disposition == "Duplicate"' || return 1
  dash_login && dash_html && recover_named_stop "$stopped"
}
finish_release() {
  local wait
  wait_for_kind all || return 1
  hook_signal && hook_duplicate || return 1
  cli admin workflows get "$run" | jq -e '.ok and any(.result.openWaits[]; .kind == "all" and .received == 1 and .members == 2)' || return 1
  dash_json "/runwick/workflows/$run" 'any(.props.run.openWaits[]; .kind == "all" and .received == 1 and .members == 2)' || return 1
  if [ "${1:-}" = refusals ]; then
    if [ "$group_restart" = on ]; then restart_partial_group || return 1; fi
    stock_refusals && stock_dashboard_refusals || return 1
  fi
  cli admin workflows signal --run "$run" --event stock --message-id inventory --payload - --command-id "$(cat /proc/sys/kernel/random/uuid)" \
    <<< '7' | jq -se --arg run "$run" 'length == 1 and (.[0] | .ok and .result.runId == $run
      and .result.messageId == "inventory" and .result.disposition == "accepted")' || return 1
  wait=$(wait_for_kind sleep) || return 1
  cli_control wake --wait "$wait" && run_completes
}
cli_groups() {
  local run
  run=$(start_release 7 stock) && finish_release refusals || return 1
  cli admin workflows steps "$run" | jq -e '.ok and [.result.items[] | select(.name == "ticket") | .attempts] == [1]'
}
wait_for_state() {
  local detail
  for _ in $(seq 30); do
    detail=$(cli admin workflows get "$1") || return 1
    if jq -e --arg state "$2" --argjson after "${3:-0}" \
      '.ok and .result.run.state == $state and .result.run.revision > $after' <<<"$detail" >/dev/null; then
      jq -er '.result.run.revision' <<<"$detail"
      return
    fi
    sleep 1
  done
  return 1
}
refused_supply() {
  local reply
  reply=$(cli controller workflows supply-result "$run" "$step" --value - --reason "packed drill" \
    --expected-revision "$1" --expected-generation 1 --command-id "$(cat /proc/sys/kernel/random/uuid)" <<<"$2") && return 1
  jq -e --arg code "$3" '.ok == false and .error.code == $code' <<<"$reply"
}
controller_tab() {
  local cookies="$work/controller.cookies" page="$work/controller.html"
  inns curl -fsS -c "$cookies" -o /dev/null "$base/login/controller" || return 1
  inns curl -fsS -b "$cookies" -c "$cookies" "$base$step_path" -o "$page" || return 1
  ! grep -q 'packed-note-71f4' "$page" || return 1
  inns curl -fsS -b "$cookies" -H 'X-Inertia: true' -H "X-Inertia-Version: $(page_field version)" "$base$step_path" |
    jq -e --argjson rev "$revision" --arg run "$run" --arg step "$step" '
      .component == "WorkflowRun" and .props.run.run.runId == $run and .props.step.step.stepId == $step
      and any(.props.steps.items[]; .stepId == $step)
      and .props.run.run.revision == $rev and .props.run.run.generation == 1
      and .props.run.run.attentionCode == "ticket_missing" and .props.run.allowedActions == ["supply-result"]
      and (tostring | contains("packed-note-71f4") | not)'
}
stale_tab() {
  local csrf command
  csrf=$(dashboard_csrf "$work/controller.html")
  [ -n "$csrf" ] || return 1
  command=$(cat /proc/sys/kernel/random/uuid) || return 1
  inns curl -fsS -b "$work/controller.cookies" -H "X-Runwick-Csrf: $csrf" -H "X-Runwick-Command-Id: $command" \
    -H 'X-Inertia: true' -H "X-Inertia-Version: $(page_field version)" -H 'Content-Type: application/json' \
    -d "{\"expectedRevision\":$revision,\"expectedGeneration\":1,\"value\":7,\"reason\":\"stale tab\"}" \
    "$base$step_path/supply-result" | jq -e --arg cmd "$command" --argjson rev "$current" '
      .props.outcome.commandId == $cmd and .props.outcome.code == "stale_revision"
      and .props.run.run.revision == $rev and .props.run.run.state == "needs_attention"
      and (tostring | contains("packed-note-71f4") | not)'
}
dashboard_direct_access() {
  local dash_user path expected status response="$work/direct-access.json" version
  version=$(page_field version) || return 1
  # Use a known, existing run and step. A missing route must not count
  # as proof that the other queue cannot see them.
  for dash_user in reader elsewhere viewer; do
    dash_login || return 1
    case "$dash_user" in
      reader) expected=200 ;;
      elsewhere) expected=404 ;;
      viewer) expected=403 ;;
    esac
    for path in "/runwick/workflows/$run" "$step_path"; do
      status=$(inns curl -sS -b "$(jar)" -H 'X-Inertia: true' -H "X-Inertia-Version: $version" \
        -o "$response" -w '%{http_code}' "$base$path") || return 1
      echo "dashboard direct access: $dash_user $path $status"
      [ "$status" = "$expected" ] && ! grep -q 'packed-note-71f4' "$response" || return 1
      if [ "$dash_user" = reader ]; then
        jq -e --arg run "$run" --argjson rev "$current" '
          .props.run.run.runId == $run and .props.run.run.revision == $rev
          and .props.run.run.attentionCode == "ticket_missing" and .props.run.allowedActions == []' "$response" || return 1
      else
        ! grep -q 'ticket_missing' "$response" || return 1
      fi
    done
  done
  rm -f "$response"
}
check_disclosure() {
  local who status response="$work/reveal.json" url="$api/v1/workflows/$run"
  dashboard_direct_access || return 1
  cli reader workflows get "$run" | jq -e --arg run "$run" '
    .result.run.runId == $run and .result.run.state == "needs_attention" and .result.run.attentionCode == "ticket_missing"
    and .result.elapsedMs >= 0 and .result.allowedActions == []' || return 1
  inns curl -fsS -H 'Authorization: Bearer token-for-reader' "$url" | jq -e --arg run "$run" --argjson rev "$current" '
    .run.runId == $run and .run.state == "needs_attention" and .run.revision == $rev
    and (tostring | contains("packed-note-71f4") | not)' || return 1
  status=$(inns curl -sS -H 'Authorization: Bearer token-for-elsewhere' -o "$response" -w '%{http_code}' "$url") || return 1
  [ "$status" = 404 ] && ! grep -q 'packed-note-71f4' "$response" || return 1
  for who in reader controller support; do
    status=$(inns curl -sS -H "Authorization: Bearer token-for-$who" -H 'Content-Type: application/json' \
      -d '{"target":"input","reason":"packed disclosure"}' -o "$response" -w '%{http_code}' "$url/payload:reveal") || return 1
    if [ "$who" = support ]; then
      [ "$status" = 200 ] && jq -e '.value.privateNote == "packed-note-71f4"' "$response" || return 1
    else
      [ "$status" = 403 ] && ! grep -q 'packed-note-71f4' "$response" || return 1
    fi
  done
  rm -f "$response"
  cli admin audit list --target-kind workflow --target-id "$run" | jq -e '
    [.result.items[] | select(.operation == "RevealPayload") | [.actorSubject,.reason]] == [["support","packed disclosure"]]' || return 1
  dash_json "/runwick/workflows/$run" '.props.run.run.state == "needs_attention" and (tostring | contains("packed-note-71f4") | not)' || return 1
  ! grep -q 'packed-note-71f4' "$dir/host.txt" "$dir"/cli-*.json
}
bulk_pause_resume() {
  local target=$1 rev=$2 stale=$3 stale_rev=$4 action batch items first replay paused
  for action in pause resume; do
    batch=$(cat /proc/sys/kernel/random/uuid) || return 1
    items=$(jq -cn --arg id "$target" --arg action "$action" --argjson rev "$rev" \
      --arg stale "$stale" --argjson old "$stale_rev" '
      {runId:$stale,action:"cancel",expectedRevision:($old-1),expectedGeneration:1},
      {runId:$id,action:$action,expectedRevision:$rev,expectedGeneration:1}') || return 1
    # The stale first item must neither stop the batch nor acquire a fresh
    # revision on replay. The second item changes state exactly once.
    local -a args=(workflows bulk --file - --confirm --command-id "$batch" --reason "packed bulk")
    first=$(cli admin "${args[@]}" <<<"$items") || return 1
    replay=$(cli admin "${args[@]}" <<<"$items") || return 1
    jq -e --arg id "$target" --arg stale "$stale" --argjson replay "$replay" '
      def ordered: .ok and [.result.items[].runId] == [$stale,$id]
        and [.result.items[].status] == ["rejected","applied"]
        and .result.items[0].code == "stale_revision";
      ordered and ($replay | ordered) and .result.items[1].result.replayed == false
      and $replay.result.items[1].result == (.result.items[1].result + {replayed:true})' <<<"$first" || return 1
    paused=false
    if [ "$action" = pause ]; then paused=true; fi
    rev=$(cli admin workflows get "$target" | jq -er --argjson paused "$paused" --argjson rev "$rev" '
      select(.ok and .result.run.paused == $paused and .result.run.revision > $rev) | .result.run.revision') || return 1
    [ "$(wait_for_state "$stale" needs_attention)" = "$stale_rev" ] || return 1
  done
  cli admin audit list --target-kind workflow --target-id "$target" | jq -e '
    [.result.items[] | select(.operation == "WorkflowPause" or .operation == "WorkflowResume") |
      [.operation,.actorSubject,.reason]] | sort ==
      [["WorkflowPause","admin","packed bulk"],["WorkflowResume","admin","packed bulk"]]' || return 1
  cli admin audit list --target-kind workflow --target-id "$stale" | jq -e '
    .ok and all(.result.items[]; .operation != "WorkflowCancel")'
}
cli_repair() {
  local run other revision other_revision step step_path retry cancel batch first replay current
  run=$(start_release -1 dashboard) && other=$(start_release -2) || return 1
  revision=$(wait_for_state "$run" needs_attention) && other_revision=$(wait_for_state "$other" needs_attention) || return 1
  bulk_pause_resume "$other" "$other_revision" "$run" "$revision" || return 1
  other_revision=$(wait_for_state "$other" needs_attention "$other_revision") || return 1
  step=$(cli admin workflows steps "$run" | jq -er '.result.items[] | select(.name == "ticket" and .errorCode == "ticket_missing") | .stepId') || return 1
  step_path="/runwick/workflows/$run/steps/$step"
  controller_tab || return 1
  retry=$(jq -cn --arg id "$run" --arg step "$step" --argjson rev "$revision" \
    '{runId:$id,action:"retry",expectedRevision:$rev,expectedGeneration:1,stepId:$step}') || return 1
  cancel=$(jq -cn --arg id "$other" --argjson rev "$other_revision" \
    '{runId:$id,action:"cancel",expectedRevision:$rev,expectedGeneration:1}') || return 1
  batch=$(cat /proc/sys/kernel/random/uuid) || return 1
  local -a args=(workflows bulk --file - --confirm --command-id "$batch")
  # Interrupt after item one. Replaying the whole file must not retry it again.
  cli admin "${args[@]}" <<<"$retry" | jq -e '.ok and .result.items[0].result.replayed == false' || return 1
  first=$(printf '%s\n' "$retry" "$cancel" | cli admin "${args[@]}") || return 1
  replay=$(printf '%s\n' "$retry" "$cancel" | cli admin "${args[@]}") || return 1
  jq -e --arg a "$run" --arg b "$other" --argjson replay "$replay" '
    .ok and $replay.ok and [.result.items[].runId] == [$a,$b]
    and [.result.items[].status] == ["applied","applied"] and [.result.items[].result.replayed] == [true,false]
    and $replay.result == (.result | .items[].result.replayed = true)' <<<"$first" || return 1
  wait_for_state "$other" cancelled || return 1
  current=$(wait_for_state "$run" needs_attention "$revision") || return 1
  # Capture both histories before the next repair, including the settled
  # cancellation which was not present in the earlier pause/resume audit.
  local target
  for target in "$run" "$other"; do
    cli admin workflows history "$target" | jq -e '.ok' || return 1
    cli admin audit list --target-kind workflow --target-id "$target" | jq -e '.ok' || return 1
  done
  python3 eng/evidence/wf43-bulk.py "$dir" || return 1
  stale_tab && check_disclosure || return 1
  refused_supply "$revision" 7 stale_revision && refused_supply "$current" '{}' workflow_result_type_mismatch || return 1
  [ "$(wait_for_state "$run" needs_attention)" = "$current" ] || return 1
  echo 7 >"$work/ticket.json"
  cli_control supply-result "$step" --value "@$work/ticket.json" && finish_release || return 1
  cli admin audit list --target-kind workflow --target-id "$run" | jq -e '
    [.result.items[] | select(.operation == "WorkflowRetryStep") | .actorSubject] == ["admin"]
    and [.result.items[] | select(.operation == "WorkflowSupplyResult") | [.actorSubject,.reason]] == [["controller","packed drill"]]' || return 1
  repaired=$run
}
expired_disclosure() {
  local run=$repaired who status response="$work/expired.json" expected
  has_order_id || return 1
  local url="$api/v1/workflows/$run"
  dash_json "/runwick/workflows/$run" '.props.run.run.state == "completed" and (.props.steps.items | length > 0)' || return 1
  python3 eng/evidence/wf43-age.py "$store" "$holder" "$work/sqlite.db" "$run" || return 1
  # Let the installed worker perform its normal idle cleanup pass.
  for _ in $(seq 100); do
    inns curl -fsS -H 'Authorization: Bearer token-for-reader' "$url" -o "$response" || return 1
    if jq -e '.run.detailExpired == true' "$response" >/dev/null; then break; fi
    sleep 1
  done
  jq -e '.run.detailExpired == true and .run.state == "completed" and (tostring | contains("packed-note-71f4") | not)' "$response" || return 1
  for who in reader controller support; do
    expected=403
    if [ "$who" = support ]; then expected=410; fi
    status=$(inns curl -sS -H "Authorization: Bearer token-for-$who" -H 'Content-Type: application/json' \
      -d '{"target":"input","reason":"after expiry"}' -o "$response" -w '%{http_code}' "$url/payload:reveal") || return 1
    [ "$status" = "$expected" ] && ! grep -q 'packed-note-71f4' "$response" || return 1
  done
  dash_json "/runwick/workflows/$run" '.props.run.run.detailExpired == true
    and all(.props.steps,.props.analysis,.props.history; .expired == true and (has("items") | not))
    and (tostring | contains("packed-note-71f4") | not)' WorkflowRun run,steps,analysis,history || return 1
  cli admin audit list --target-kind workflow --target-id "$run" | jq -e '
    [.result.items[] | select(.operation == "RevealPayload") | [.actorSubject,.reason]] == [["support","packed disclosure"]]'
}
run_completes() {
  local s=""
  for _ in $(seq 90); do
    s=$(cli admin workflows get "$run" | jq -r '.result.run.state // empty')
    [ "$s" = completed ] && return 0
    sleep 1
  done
  echo "last state: $s"; return 1
}
has_order_id() { [[ $run =~ ^[0-9a-f]{8}-([0-9a-f]{4}-){3}[0-9a-f]{12}$ ]]; }
order_reply() { jq -se --arg run "$run" --arg check "$1" -f eng/evidence/wf-order-cli.jq; }
cli_list() { cli admin workflows list | order_reply list; }
cli_get() { cli admin workflows get "$run" | order_reply get; }
cli_stats() { cli admin workflows stats --name order.fulfil | order_reply stats; }
cli_compare() { cli admin workflows compare --name order.fulfil | order_reply compare; }
compare_versions() {
  local run v step figures query='workflows/compare?name=consumer.quote&aVersion=1&bVersion=2'
  for v in 1 2; do
    run=$(cli admin workflows start consumer.quote --version "$v" --input - --command-id "$(cat /proc/sys/kernel/random/uuid)" \
      <<< '{"units":3}' | jq -er '.result.runId') || return 1
    run_completes || return 1
  done
  # One completed sample per version: align logical steps but withhold duration percentiles.
  figures='.a.runs == 1 and .b.runs == 1 and .a.durations == 1 and .b.durations == 1
    and .a.durationP95Ms == null and .b.durationP95Ms == null
    and [.steps[] | [.name,.change,.aRuns,.bRuns]] == [["legacy","removed",1,0],["quote","contract_changed",1,1],["rate","new",0,1]]'
  local empty_side='all(.a,.b; .runs == 0 and .sampled == 0 and .durations == 0 and .live == 0
    and .states == {} and .attentionCodes == {} and .completionRate == null) and .steps == []'
  local expected identity dash_user
  for identity in admin reader elsewhere; do
    dash_user=$identity
    expected=$figures
    if [ "$identity" = elsewhere ]; then expected=$empty_side; fi
    expected=".name == \"consumer.quote\" and .a.drillDown.version == 1 and .b.drillDown.version == 2 and ($expected)"
    echo "comparison: $identity CLI, HTTP, dashboard"
    cli "$identity" workflows compare --name consumer.quote --a-version 1 --b-version 2 |
      jq -e ".result | $expected" || return 1
    inns curl -fsS -H "Authorization: Bearer token-for-$identity" "$api/v1/$query" |
      jq -e "$expected" || return 1
    dash_login || return 1
    dash_json "/runwick/$query" ".props.comparison | $expected" || return 1
  done
  step=$(cli admin workflows steps "$run" | jq -er '.result.items[] | select(.name == "rate" and .attempts == 2) | .stepId') || return 1
  local resources='.usage == null'
  if [ "$usage" = on ]; then
    resources='(.usage.processCpuMicroseconds | type == "number" and . >= 0) and .usage.overlappingAttempts == 0'
  fi
  for identity in admin reader; do
    dash_user=$identity
    dash_json "/runwick/workflows/$run" ".props.analysis | .provisional == false and any(.criticalPath[]; .recordId == \"$step\")" \
      WorkflowRun analysis || return 1
    dash_json "/runwick/workflows/$run/steps/$step" ".props.step.attempts | length == 2 and .[0].outcome == \"retry\"
      and .[1].outcome == \"succeeded\" and all(.[]; $resources)" || return 1
  done
}
cli_attr() { # both raw replies go to the log first, so a refusal (ok:false) shows its error code
  local acme nobody
  acme=$(cli admin workflows list --attr tenant=acme) || true
  nobody=$(cli admin workflows list --attr tenant=nobody) || true
  echo "tenant=acme: $acme"; echo "tenant=nobody: $nobody"
  jq -e --arg r "$run" '.ok and any(.result.items[]; .runId == $r)' <<<"$acme" \
    && jq -e '.ok and (.result.items | length) == 0' <<<"$nobody"
}
cli_analyze() { cli admin workflows analyze "$run" --baseline | order_reply analyze; }
cli_viewer() { local out rc=0; out=$(cli viewer workflows list) || rc=$?; echo "$out"; [ "$rc" = 5 ] && order_reply viewer <<<"$out"; }

dash_user=admin
jar() { echo "$work/cookies-$store-$dash_user"; }
dash_login() { inns curl -sS -o /dev/null -w '%{http_code}\n' -c "$(jar)" "$base/login/$dash_user" | grep -qx 302; }
dash_html() { # the first visit: HTML with the page object; kept as page.html
  inns curl -sS -b "$(jar)" -c "$(jar)" -o "$dir/page.html" -w '%{http_code}\n' "$base/runwick/workflows" | grep -qx 200 \
    && grep -q '<script data-page="app" type="application/json">' "$dir/page.html"
}
page_field() { python3 -c 'import re, sys, json
m = re.search(r"<script data-page=\"app\" type=\"application/json\">(.*?)</script>", open(sys.argv[1]).read(), re.S)
print(json.loads(m.group(1))[sys.argv[2]])' "$dir/page.html" "$1"; }
dash_json() { # dash_json <path> <jq test> [component data]: an Inertia visit (or a partial reload of one prop) tested with jq
  local h=(-H 'X-Inertia: true' -H "X-Inertia-Version: $(page_field version)")
  [ -n "${4:-}" ] && h+=(-H "X-Inertia-Partial-Component: $3" -H "X-Inertia-Partial-Data: $4")
  inns curl -sS -f -b "$(jar)" -c "$(jar)" "${h[@]}" "$base$1" | jq -e "$2"
}
order_pages() {
  # Before any fork/edit: model the original run only. WF23 has no exporter
  # or control commands; WF43 holds the webhook during pause and retries pen.
  local url="/runwick/workflows/$run" steps history step expected attempt_model i
  steps=$(cli admin workflows steps "$run" | jq -ec 'select(.ok) | .result.items |
    select(map(.name) == ["charge","ship","ship"] and all(.[]; .generation == 1 and .state == "succeeded")) |
    map([.stepId,.name,.attempts,.dependsOn])') || return 1
  history=$(cli admin workflows history "$run" | jq -ec 'select(.ok) | [.result.items[] |
    [.commandId,.operation,.effect,.generation,.resultingRevision]]') || return 1
  expected='[]'
  attempt_model='[1,1,1]'
  if [ "$mode" = wf43 ]; then
    expected='[["WorkflowPause","paused",1],["WorkflowResume","resumed",1]]'
    attempt_model='[1,1,2]'
  fi
  jq -e --argjson expected "$expected" 'map(.[1:4]) == $expected' <<<"$history" || return 1
  jq -e --argjson attempts "$attempt_model" '
    (map(.[2]) | sort) == $attempts and (map(.[0]) | unique | length) == 3
    and .[0][3] == [] and .[1][3] == [.[0][0]] and .[2][3] == [.[0][0]]' <<<"$steps" || return 1
  dash_json /runwick/workflows "any(.props.workflows.items[]; .runId == \"$run\" and .state == \"completed\")" || return 1
  dash_json "$url" ".props.run.run.runId == \"$run\" and [.props.steps.items[] | [.stepId,.name,.attempts,.dependsOn]] == $steps" || return 1
  dash_json "$url" "[.props.history.items[] | [.commandId,.operation,.effect,.generation,.resultingRevision]] == $history" WorkflowRun history || return 1
  for i in 0 1 2; do
    step=$(jq -er ".[$i][0]" <<<"$steps") || return 1
    [[ $step =~ ^[0-9a-f]{64}$ ]] || return 1
    expected=$(jq -ec --arg id "$step" '.[] | select(.[0] == $id) |
      if .[2] == 2 then ["exception","succeeded"] else ["succeeded"] end' <<<"$steps") || return 1
    dash_json "$url/steps/$step" ".component == \"WorkflowRun\" and .props.run.run.runId == \"$run\"
      and [.props.steps.items[] | [.stepId,.name,.attempts,.dependsOn]] == $steps
      and .props.step.step.stepId == \"$step\" and [.props.step.attempts[].outcome] == $expected" || return 1
  done
}
dash_assets() { # every script and style the HTML names is served by the host and equals the prebuilt dist inside Runwick.Dashboard
  local js=0 css=0 f parents asset revision=""
  if [ "${SKIP_PACK:-0}" = 1 ]; then
    # A retained feed can predate the harness checkout. Compare against
    # the exact source revision carried in the dashboard package.
    revision=$(python3 - "$feed/Runwick.Dashboard.$version.nupkg" <<'PY'
import sys, xml.etree.ElementTree as ET, zipfile
with zipfile.ZipFile(sys.argv[1]) as package:
    spec = ET.fromstring(package.read("Runwick.Dashboard.nuspec"))
    print(spec.find("./{*}metadata/{*}repository").get("commit"))
PY
    ) || return 1
    [[ $revision =~ ^[0-9a-f]{40}$ ]] || return 1
    echo "dashboard package revision: $revision"
  fi
  for f in $(grep -oE '/runwick/assets/[^"]+' "$dir/page.html" | sort -u); do
    inns curl -sS -f -b "$(jar)" -o "$work/asset" "$base$f" || return 1
    asset="src/Runwick.Dashboard/dist/assets/${f##*/}"
    if [ -n "$revision" ]; then
      git show "$revision:$asset" >"$work/expected-asset" || return 1
      asset="$work/expected-asset"
    fi
    cmp "$work/asset" "$asset" || return 1
    case "$f" in *.js) js=1 ;; *.css) css=1 ;; esac
    echo "served from the package: $f ($(stat -c %s "$work/asset") bytes)"
  done
  [ "$js" = 1 ] && [ "$css" = 1 ] || return 1
  # No Node: nothing JavaScript in the published app, and no node process under the host.
  find "$work/consumer/out" \( -name '*.js' -o -name '*.mjs' -o -name node_modules \) | grep . && return 1
  parents=$(pgrep -d, -P "$hostpid" || true)
  ! pgrep -l -x node -P "${parents:+$parents,}$hostpid"
}

exporter_off() {
  [ -s "$dir/host-env.txt" ] && [ ! -e "$dir/otlp-counts.json" ] && ! grep -Eq '^(RW_OTLP|OTEL_.*)=' "$dir/host-env.txt"
}
otlp_seen() { # the local receiver got OTLP trace and metric exports from the host
  for _ in $(seq 40); do
    [ -s "$dir/otlp-counts.json" ] && jq -e '(.["/v1/traces"] // 0) > 0 and (.["/v1/metrics"] // 0) > 0' "$dir/otlp-counts.json" && return 0
    sleep 1
  done
  cat "$dir/otlp-counts.json" 2>/dev/null; return 1
}
egress_none() { # every inet address the host and the CLI connected or sent to: loopback only, and no DNS
  python3 - "$dir" "$exporter" "$store" "$group_restart" <<'PY'
import ipaddress, pathlib, re, sys
root = pathlib.Path(sys.argv[1])
offline = sys.argv[2] == "off"
replies = set(root.glob("cli-*.json"))
expected = {root / "strace-first-host.txt", root / "strace-host.txt"} | {root / f"strace-{p.name}.txt" for p in replies}
if sys.argv[4] == "on":
    expected.add(root / "strace-group-host.txt")
traces = set(root.glob("strace-*.txt"))
if not replies or traces != expected:
    sys.exit("missing CLI evidence or unmatched host/CLI traces")
call = re.compile(r"\b(connect|sendto|sendmsg|bind)\(")
addr = re.compile(r'sa_family=AF_INET6?, sin6?_port=htons\((\d+)\).*?(?:inet_addr\("([^"]+)"\)|inet_pton\(AF_INET6, "([^"]+)")')
total, bad = 0, []
for name in sorted(traces):
    before = total
    bound = False
    pending_binds = set()
    for line in open(name):
        # strace -f interleaves threads. Only the matching thread's
        # successful return completes a pending listener witness.
        resumed = re.match(r"^\s*(\d+)\s+<\.\.\. bind resumed>(.*)", line)
        if resumed:
            tid, result = resumed.groups()
            if tid in pending_binds and re.fullmatch(r"\s*\)\s*=\s*0\s*", result):
                bound = True
            pending_binds.discard(tid)
            continue
        operation = call.search(line)
        if not operation:
            continue
        thread = re.match(r"^\s*(\d+)\s+", line)
        if thread:
            pending_binds.discard(thread[1])
        matches = list(addr.finditer(line))
        if "sa_family=AF_INET" in line and not matches:
            sys.exit(f"unparsed network address in {name}")
        for m in matches:
            ip = ipaddress.ip_address(m.group(2) or m.group(3))
            ip = getattr(ip, "ipv4_mapped", None) or ip
            if operation.group(1) == "bind":
                # The file-backed first peer can die without a single
                # outbound call. Its HTTP listener is a positive trace
                # witness, not an outbound connection.
                if str(ip) == "127.0.0.1" and int(m.group(1)) == 5800:
                    if re.search(r"=\s*0\s*$", line):
                        bound = True
                    elif thread and line.rstrip().endswith("<unfinished ...>"):
                        pending_binds.add(thread[1])
                continue
            total += 1
            port = int(m.group(1))
            if offline and port in (4317, 4318):
                sys.exit(f"unexpected OTLP connection in {name}")
            if not ip.is_loopback or port == 53:
                bad.append(f"{name}: {line.strip()}")
    if name.name == "strace-group-host.txt":
        if not bound:
            sys.exit("missing group replacement loopback listener bind")
    elif name.name == "strace-first-host.txt":
        if not bound:
            sys.exit("missing first peer loopback listener bind")
        print(f"first peer bound 127.0.0.1:5800; {total - before} inet connect/send calls")
    elif name.name == "strace-host.txt" and offline and sys.argv[3] == "sqlite":
        if not bound:
            sys.exit("missing replacement peer loopback listener bind")
        print(f"replacement peer bound 127.0.0.1:5800; {total - before} inet connect/send calls")
    elif total == before:
        sys.exit(f"no network calls captured in {name}")
print(f"{len(traces)} trace files, {total} inet connect/send calls, {len(bad)} to a non-loopback address or DNS")
for b in bad[:50]:
    print("EGRESS", b)
sys.exit(1 if bad else 0)
PY
}
no_cloud() { # nothing asks for or mentions a Cloud setting, enrollment, entitlement or billing; the app has no settings file
  ! grep -i -n -E 'cloud|enrol|entitlement|licen[cs]e.?key|billing' "$dir/first-host.txt" "$dir/host.txt" "$dir/host-env.txt" "$dir"/cli-*.json \
    && ! find "$work/consumer/out" -name 'appsettings*.json' | grep .
}
plain_jobs() {
  local out
  out=$(inns env -i PATH="$clean_path" HOME="$work/home" RW_STORE="$store" RW_CONN="$conn" RW_PLAIN=1 dotnet "$work/consumer/out/Consumer.dll" 2>&1)
  echo "$out"; grep -q '^5 handled' <<<"$out"
}

stop_host() { # SIGTERM to the dotnet process (under strace it is strace's child), then wait; kill -9 after 60 s
  [ -n "$hostpid" ] || return 0
  local target=$hostpid
  [ ${#tracer[@]} -gt 0 ] && target=$(pgrep -P "$hostpid" | head -1)
  kill -TERM "${target:-$hostpid}" 2>/dev/null || true
  for _ in $(seq 60); do kill -0 "$hostpid" 2>/dev/null || break; sleep 1; done
  kill -9 "$hostpid" ${target:+"$target"} 2>/dev/null || true
  wait "$hostpid" 2>/dev/null || true
  hostpid=""
}

charge_counts() {
  local calls=1 effects=1 digest file
  if [ "$1" = resumed ] && [ "$profile" != checkpoint ]; then calls=2; fi
  if [ "$profile" = nonidempotent ]; then effects=$calls; fi
  [ "$(wc -l <"$ledger/calls")" = "$calls" ] || return 1
  [ "$(sort -u "$ledger/calls" | wc -l)" = 1 ] || return 1
  digest=$(awk -v id="$order" 'NR == 1 && $1 == id {print $2}' "$ledger/calls") || return 1
  [[ $digest =~ ^[0-9a-f]{64}$ ]] || return 1
  [ "$profile" = nonidempotent ] || [ -f "$ledger/$digest" ] || return 1
  [ "$(find "$ledger" -type f ! -name calls | wc -l)" = "$effects" ] || return 1
  for file in "$ledger"/*; do
    [ "$file" = "$ledger/calls" ] || [ "$(cat "$file")" = "$order" ] || return 1
  done
  echo "charge $profile $1: calls=$calls distinctKeys=1 effects=$effects"
}
cut_first_peer() {
  local rc=0 cut=checkpoint
  if [ "$profile" != checkpoint ]; then cut=before; fi
  # Require independent network observations from each peer.
  timeout -k 10 150 "${NS[@]}" env -i "${envs[@]}" RW_CUT="$cut" "${tracer[@]}" -o "$dir/strace-first-host.txt" \
    dotnet "$work/consumer/out/Consumer.dll" >"$dir/first-host.txt" 2>&1 || rc=$?
  [ "$rc" = 137 ] && grep -qx "CUT charge $cut" "$dir/first-host.txt" && charge_counts cut &&
    cp -r "$ledger" "$dir/charge-cut"
}
recovered_charge() {
  grep -qx "BOUND $run" "$dir/first-host.txt" && grep -qx "BOUND $run" "$dir/host.txt" && charge_counts resumed || return 1
  cli admin workflows steps "$run" | order_reply recovered
}
completed_order() {
  charge_counts resumed && [ "$(grep -Fc "Receipt sent for order $order." "$dir/host.txt")" = 1 ] || return 1
  cp -r "$ledger" "$dir/charge-completed" || return 1
  cli admin workflows steps "$run" | order_reply steps
}

run_store() {
  local repaired=""
  store=$1 dir="$evid/$1"
  if [ -e "$dir/charge-cut" ] || [ -e "$dir/charge-completed" ]; then
    echo "Use a fresh evidence directory for $store" >&2
    exit 2
  fi
  mkdir -p "$dir"
  rm -f "$dir"/cli-*.json "$dir"/strace-*.txt "$dir/otlp-counts.json"
  log="$dir/log.txt"
  : >"$log"
  results=("${setup[@]}")
  echo "== $mode $store: commit $(git rev-parse --short HEAD), Runwick $version, $(date -u +%FT%TZ)" | tee -a "$log"
  holder="rw-ev-$mode-$store-$$"
  case $store in
    postgres) docker run -d --name "$holder" --network none -e POSTGRES_PASSWORD=pg postgres:18 -c max_connections=500
      conn="Host=127.0.0.1;Port=5432;Username=postgres;Password=pg;Database=postgres" ;;
    redis) docker run -d --name "$holder" --network none redis:8.2 redis-server --appendonly yes --appendfsync always \
        --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no
      conn="127.0.0.1:6379" ;;
    sqlite) docker run -d --name "$holder" --network none busybox:musl sleep 86400
      conn="Data Source=$work/sqlite.db" ;;
    *) echo "unknown store $store"; return 1 ;;
  esac >>"$log" 2>&1
  for _ in $(seq 60); do
    case $store in
      postgres) docker exec "$holder" pg_isready -q -h 127.0.0.1 -U postgres && break ;;
      redis) [ "$(docker exec "$holder" redis-cli ping 2>/dev/null)" = PONG ] && break ;;
      *) break ;;
    esac
    sleep 1
  done
  NS=(nsenter -t "$(docker inspect -f '{{.State.Pid}}' "$holder")" -n)
  check "the host's network namespace has only loopback: no route, a public address is unreachable" no_route

  local envs=(PATH="$clean_path" HOME="$work/home" RW_STORE="$store" RW_CONN="$conn" RW_PORT=5800)
  local order ledger
  tracer=()
  if [ "$mode" = wf43 ]; then
    order=$(cat /proc/sys/kernel/random/uuid)
    ledger="$work/charges-$store"
    mkdir "$ledger" || return 1
    envs+=(RW_ORDER_ID="$order" RW_LEDGER="$ledger" RW_PUBLICATION="$(realpath "$dir")/publication.keys" RW_USAGE="$usage")
    if [ "$profile" = nonidempotent ]; then envs+=(RW_IGNORE_KEY=1); fi
    tracer=(strace -f -qq --seccomp-bpf -e trace=connect,sendto,sendmsg,bind)
    check "first one-slot peer deduplicates the start and dies at the charge cut ($profile)" cut_first_peer
    if [ "$timer_race" = on ]; then envs+=(RW_TIMER_RACE=1); fi
    tracer+=(-o "$dir/strace-host.txt")
  fi
  if [ "$mode" = wf43 ] && [ "$exporter" = local ]; then
    envs+=(RW_OTLP=http://127.0.0.1:4318)
    # Check the literal fixture marker in uncompressed OTLP bytes without retaining payloads or decoding spans.
    inns python3 -c 'import http.server, json, os, sys
counts = {}
class H(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        payload = self.rfile.read(int(self.headers.get("Content-Length") or 0))
        if not payload or len(payload) != int(self.headers["Content-Length"]) or self.headers.get("Content-Encoding", "identity") != "identity":
            counts["uninspected"] = counts.get("uninspected", 0) + 1
        if b"packed-note-71f4" in payload:
            counts["privateNote"] = counts.get("privateNote", 0) + 1
        counts[self.path] = counts.get(self.path, 0) + 1
        with open(sys.argv[1] + ".tmp", "w") as out:
            json.dump(counts, out)
        os.replace(sys.argv[1] + ".tmp", sys.argv[1])
        self.send_response(200); self.send_header("Content-Type", "application/x-protobuf"); self.send_header("Content-Length", "0"); self.end_headers()
    def log_message(self, *a): pass
http.server.HTTPServer(("127.0.0.1", 4318), H).serve_forever()' "$dir/otlp-counts.json" >>"$log" 2>&1 &
    otlppid=$!
  fi
  for e in "${envs[@]}"; do case $e in RW_CONN=*) echo "RW_CONN=<the store connection, not recorded>" ;; *) echo "$e" ;; esac; done >"$dir/host-env.txt"
  # Clear any earlier readiness line before the background process is scheduled.
  : >"$dir/host.txt" || return 1
  "${NS[@]}" env -i "${envs[@]}" "${tracer[@]}" dotnet "$work/consumer/out/Consumer.dll" >>"$dir/host.txt" 2>&1 &
  hostpid=$!
  for _ in $(seq 240); do grep -q '^READY' "$dir/host.txt" && break; kill -0 "$hostpid" 2>/dev/null || break; sleep 1; done
  run=$(sed -n 's/^RUN //p' "$dir/host.txt")
  check "the packed consumer starts: order parked for approval, 3 ordinary jobs handled beside it" \
    grep -q '^READY' "$dir/host.txt"
  check "one order ID is available for the operator checks" has_order_id
  if has_order_id; then
    check "the application's webhook refuses a wrong secret (401)" hook_refused
    if [ "$mode" = wf43 ]; then
      check "replacement resumes the same order with expected calls and effects but one saved charge ($profile)" recovered_charge
      check "parked order released ownership and all three ordinary jobs settled" order_settled parked 0
      check "CLI pause replays the receipt and leaves one history row" cli_control pause
    fi
    if [ "$mode" = wf43 ]; then
      check "the webhook drops the accepted approval response and the immediate retry is Duplicate" lost_approval
      if [ "$timer_race" = on ]; then
        check "obsolete approval timer settled while paused with no extra wake" order_settled raced 0
        check "timer and signal met before dispatch" diff -u \
          <(grep '^Approval race ' "$dir/host.txt" | LC_ALL=C sort) \
          <(printf '%s\n' "Approval race runwick.workflow.signal: True $run Duplicate" "Approval race runwick.workflow.wake: True $run stale")
      fi
    else
      check "a signal delivered through the application's webhook is Accepted" hook_signal
    fi
    if [ "$mode" = wf43 ]; then
      check "the paused order consumed the approval but has not resumed" cli_held
      check "CLI resume replays the receipt and leaves one history row" cli_control resume
    fi
    check "the run completes after the signal (CLI workflows get)" run_completes
    if [ "$mode" = wf43 ]; then
      check "one-slot order finished with expected charge counts and sent the receipt once ($profile)" completed_order
      check "both payment ledgers match the original run's charge key and preserve the first effect" \
        python3 eng/evidence/wf43-charge.py "$dir" "$profile"
      check "receipt settled with no child link, eligible activation, lease or permit left" order_settled completed 1
      check "stored waits, consumed approval, attempts, dependencies and activations match the order model" \
        python3 eng/evidence/wf43-order.py "$store" "$holder" "$work/sqlite.db" "$run"
    fi
    check "the webhook retry after completion is Duplicate" hook_duplicate
    check "CLI workflows list shows the run" cli_list
    check "CLI workflows get: completed, version 1, attribute tenant=acme" cli_get
    check "CLI workflows stats counts it" cli_stats
    check "CLI comparison aligns charge and ship for the one completed order on both sides" cli_compare
    check "CLI attribute filter: tenant=acme finds the run, tenant=nobody finds none" cli_attr
    check "CLI analysis identifies the original order and returns a final critical path" cli_analyze
    check "a viewer without workflow grants is refused (exit 5)" cli_viewer
    check "dashboard: local cookie sign-in" dash_login
    check "dashboard: the workflows page HTML is served by the host" dash_html
    check "dashboard: scripts and styles are the package's prebuilt assets; no Node" dash_assets
    check "dashboard: workflows list" dash_json /runwick/workflows '.component == "Workflows"'
    check "dashboard: compare page" dash_json "/runwick/workflows/compare?name=order.fulfil" '.component == "WorkflowCompare" and (.props | has("comparison"))'
    check "dashboard: run page" dash_json "/runwick/workflows/$run" '.component == "WorkflowRun" and .props.run != null'
    check "dashboard: run analysis (deferred prop)" dash_json "/runwick/workflows/$run" '.props.analysis != null' WorkflowRun analysis
    check "dashboard list, run, history and all three step links and panels match the order model and CLI" order_pages
    if [ "$mode" = wf43 ]; then
      check "CLI fork replays once, inherits the charge and requires fresh approval" cli_branch fork
      check "CLI edit replays once, charges anew and ships only the replacement line" cli_branch edit
      check "branch receipts, audits, source revisions, approval and keyed shipments agree" \
        python3 eng/evidence/wf43-branches.py "$dir"
      check "branch permission, invalid input and business-ID refusals preserve all four orders" \
        inns python3 eng/evidence/wf43-branches.py "$dir" --capture-refusals
      check "rerun preserves the prefix, changes the effect key and drains before cleanup on cancellation" cli_publication
      check "any/all progress survives denied, hidden, stale and invalid signals; corrected ID succeeds, webhook deduplicates, wake replays and ticket runs once" cli_groups
      if [ "$group_restart" = on ]; then
        check "partial group and armed stop survived replacement, approval deduplicated and one ticket ran after Resume" \
          python3 eng/evidence/wf43-stock.py "$dir" --named-stop
      else
        check "partial group refusals agree with CLI delivery, wake history and completion" python3 eng/evidence/wf43-stock.py "$dir"
      fi
      check "dashboard start, stale-first bulk pause/resume and interrupted retry/cancel replay; support reveals and controller repairs" cli_repair
      check "CLI, HTTP and dashboard compare by queue; both readers see path and rate attempts (usage $usage)" compare_versions
      check "worker retention closes repaired input disclosure and preserves only the original reveal audit" expired_disclosure
      if [ "$exporter" = local ]; then
        check "telemetry export reaches the local OTLP receiver (traces and metrics)" otlp_seen
      fi
    fi
  fi
  stop_host
  [ -n "$otlppid" ] && { kill "$otlppid" 2>/dev/null; wait "$otlppid" 2>/dev/null; otlppid=""; }
  if [ "$mode" = wf43 ]; then
    if [ "$exporter" = local ]; then
      check "no private note in inspected OTLP bodies through shutdown" jq -e \
        '(.uninspected // 0) == 0 and (.privateNote // 0) == 0 and .["/v1/traces"] > 0 and .["/v1/metrics"] > 0' "$dir/otlp-counts.json"
    else
      check "no OTLP receiver or exporter configuration" exporter_off
    fi
    check "no outbound attempt to a non-loopback address or DNS (strace of the host and every CLI run)" egress_none
    check "no Cloud setting, enrollment, entitlement or billing in the config, environment, output or logs" no_cloud
  else
    check "production defaults: no exporters, no workflow registration, ordinary jobs run" plain_jobs
  fi
  docker rm -f "$holder" >/dev/null 2>&1; holder=""

  local fails
  fails=$(printf '%s\n' "${results[@]}" | grep -c '^FAIL' || true)
  {
    echo "# ${mode^^} on $store"
    echo
    echo "Commit $(git rev-parse --short HEAD), Runwick $version, $(date -u +%FT%TZ). Verdict: **$([ "$fails" = 0 ] && echo PASS || echo "FAIL, $fails checks")**."
    echo
    echo "The consumer is a clean project that references the packed packages only (eng/evidence/Consumer.cs with the sample's"
    echo "OrderFulfilment.cs), run inside the network namespace of a \`--network none\` container that holds the store, so only loopback"
    echo "exists. The CLI is the single-file publish. Sign-in is local: a cookie for the dashboard, a fixed bearer token for the CLI."
    if [ "$mode" = wf43 ]; then
      echo
      echo "Charge profile: $profile. Compare calls and effect files in charge-cut/ and charge-completed/ for the original order."
      echo "Partial-group restart: $group_restart."
      if [ "$group_restart" = on ]; then
        echo "The same kill tests an armed stop on a second release. Check ticket-*.json for the pause, recovery and single ticket attempt after Resume."
      fi
      echo "Egress capture: strace records each peer's binds and every connect, sendto and sendmsg of all peers and CLI runs. Any inet"
      echo "address that is not loopback, or any DNS port, counts as an attempt. With no route a connect fails before a packet exists,"
      echo "so a packet capture would see nothing; the system call is the attempt. OTLP exporter: $exporter."
    fi
    echo
    printf -- '- %s\n' "${results[@]}"
    echo
    echo "Files: log.txt (every check's output), host.txt (the consumer's console), host-env.txt (connection redacted), cli-*.json$([ "$mode" = wf43 ] && echo ", first-host.txt, strace-*.txt$([ "$exporter" = local ] && echo ', otlp-counts.json')")."
  } >"$dir/summary.md"
  [ "$fails" = 0 ]
}

# ---- setup, with the network
if [ "${SKIP_PACK:-0}" != 1 ]; then
  check "no package graph drift (eng/check-package-graph.sh)" bash eng/check-package-graph.sh
  check "every package packs with no warning and passes its inspection (eng/check-release.sh)" bash eng/check-release.sh
  # Never restore from an earlier feed after a failed pack or inspection.
  if [[ ${results[*]} == *"FAIL "* ]]; then
    echo "Package setup failed. See $log." >&2
    exit 1
  fi
fi
ls "$feed/Runwick.Dashboard.$version.nupkg" >/dev/null || { echo "no Runwick $version packages in $feed"; exit 1; }
mkdir -p "$work/consumer" "$work/sample"
feed_config "$work/consumer"
cat >"$work/consumer/Consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Runwick.Postgres" Version="$version" />
    <PackageReference Include="Runwick.Sqlite" Version="$version" />
    <PackageReference Include="Runwick.Redis" Version="$version" />
    <PackageReference Include="Runwick.Dashboard" Version="$version" />
    <PackageReference Include="Runwick.OpenTelemetry" Version="$version" />
    <PackageReference Include="OpenTelemetry.Extensions.Hosting" Version="1.20.1" />
    <PackageReference Include="OpenTelemetry.Exporter.OpenTelemetryProtocol" Version="1.20.1" />
  </ItemGroup>
</Project>
EOF
cp eng/evidence/Consumer.cs "$work/consumer/Program.cs"
cp samples/Runwick.Samples.Workflows/OrderFulfilment.cs "$work/consumer/"
if [ "$timer_race" = on ]; then
  # Shorten just the approval timeout in the disposable consumer copy.
  order_src="$work/consumer/OrderFulfilment.cs"
  sed -i '/WaitForEventAsync<Approval>/s/TimeSpan.FromDays(1)/TimeSpan.FromSeconds(45)/' "$order_src"
  grep -Fq 'WaitForEventAsync<Approval>("approval", timeout: TimeSpan.FromSeconds(45))' "$order_src"
fi
check "a clean consumer restores from the local feed and builds (PackageReference only, empty NuGet cache)" \
  env NUGET_PACKAGES="$work/nuget" dotnet publish "$work/consumer" -c Release -o "$work/consumer/out" --nologo -v quiet
check "the single-file CLI publishes and passes its smoke (eng/smoke-cli-publish.sh)" bash eng/smoke-cli-publish.sh linux-x64 "$work/cli"
if [ "$mode" = wf23 ]; then
  check "the packaged Grafana dashboard and Prometheus alerts ship in Runwick.OpenTelemetry, equal to ops/" packaged_ops
  feed_config "$work/sample"
  cat >"$work/sample/Sample.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Runwick.Sqlite" Version="$version" />
    <PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.14" />
    <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="10.0.14" />
  </ItemGroup>
</Project>
EOF
  cp samples/Runwick.Samples.Workflows/Program.cs samples/Runwick.Samples.Workflows/OrderFulfilment.cs "$work/sample/"
  check "the workflow sample runs unchanged from the packages, as its README says (SQLite)" sample_runs
fi
setup=("${results[@]}")
failed=0
for s in $stores; do run_store "$s" || failed=1; done
exit $failed
fi

rid=${1:-linux-x64}
feed=${RUNWICK_PACKAGE_DIR:-"$PWD/artifacts/packages"}
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)
ls "$feed"/Runwick.Sqlite."$version".nupkg >/dev/null 2>&1 || { echo "no Runwick.Sqlite $version package in $feed; run eng/check-release.sh first"; exit 1; }
sdk=$(sed -n 's|.*"version": *"\([^"]*\)".*|\1|p' global.json | head -1)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
if command -v cygpath >/dev/null; then feed=$(cygpath -m "$feed"); work_native=$(cygpath -m "$work"); else work_native=$work; fi

cat > "$work/global.json" <<EOF
{ "sdk": { "version": "$sdk", "rollForward": "disable" } }
EOF
cat > "$work/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Runwick*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
cat > "$work/FreshInstall.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RuntimeIdentifier>$rid</RuntimeIdentifier>
    <SelfContained>false</SelfContained>
    <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Runwick" Version="$version" />
    <PackageReference Include="Runwick.Sqlite" Version="$version" />
    <PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.0" />
  </ItemGroup>
</Project>
EOF
cat > "$work/Program.cs" <<'EOF'
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Runwick;

if (!typeof(SendWelcomeEmail).Assembly.IsDefined(typeof(JobScanAttribute), inherit: false))
{
    throw new InvalidOperationException("Runwick.Contracts did not generate the assembly scan.");
}

var dbPath = Path.GetFullPath("fresh.db");
var connectionString = $"Data Source={dbPath}";
await RunwickSqliteMigrations.MigrateAsync(connectionString);

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddRunwick(runwick =>
{
    runwick.Application("my-app")
        .UseSqlite(connectionString)
        .AddJobsFromAssemblyContaining<SendWelcomeEmail>();
    runwick.AddHandler<SendWelcomeEmail, SendWelcomeEmailHandler>();
    runwick.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(4)));
});

using var host = builder.Build();
await host.StartAsync();
var dispatcher = host.Services.GetRequiredService<IJobDispatcher>();
for (var i = 0; i < SendWelcomeEmailHandler.Expected; i++)
{
    await dispatcher.DispatchAsync(new SendWelcomeEmail(Guid.NewGuid()));
}

var done = await Task.WhenAny(SendWelcomeEmailHandler.AllDone.Task, Task.Delay(TimeSpan.FromSeconds(60)));
await host.StopAsync();
var ok = done == SendWelcomeEmailHandler.AllDone.Task;
Console.WriteLine(ok ? $"{SendWelcomeEmailHandler.Expected} handled" : $"timed out: {SendWelcomeEmailHandler.Handled} handled");
return ok ? 0 : 1;

[JobName("email.welcome")]
public sealed record SendWelcomeEmail(Guid UserId) : IQueueJob;

public sealed class SendWelcomeEmailHandler : IJobHandler<SendWelcomeEmail>
{
    public const int Expected = 5;
    public static int Handled;
    public static readonly TaskCompletionSource AllDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task HandleAsync(SendWelcomeEmail job, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref Handled) == Expected) AllDone.TrySetResult();
        return Task.CompletedTask;
    }
}
EOF

export NUGET_PACKAGES="$work_native/.nuget"
(cd "$work" && dotnet run --nologo -v quiet) | tee "$work/out.txt"
grep -q '^5 handled[[:space:]]*$' "$work/out.txt"
echo "$rid package install smoke OK (Runwick $version from $feed)"
