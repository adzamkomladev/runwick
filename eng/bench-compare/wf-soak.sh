#!/usr/bin/env bash
# P2 durability exercise, not a WF22 rate comparison.
# bash eng/bench-compare/wf-soak.sh postgres|sqlite|redis NEW_EVIDENCE_DIR [--quick|--mixed-hour|--trace-one]
# --mixed-hour runs the independent WF22 C admission gate. --trace-one follows a cold two-step workflow.
# WF22_DLL optionally selects a frozen Release workload directory via its Runwick.Workloads.dll.
# WF_SOAK_CAPTURE_WRITERS=1 records Linux SQLite WAL samples during a quick or full restart drill.
# One independent store per invocation. Full: 24 h, 1,000 checkpoints
# before each restart. Quick: functional check only, no retention horizon.
set -euo pipefail
store=${1:?store}
out=${2:?new evidence directory}
case "$store" in postgres|redis|sqlite) ;; *) exit 2 ;; esac
case "${3:-}" in
  "") seconds=86400; epoch=900; history=1000 ;;
  --quick) seconds=60; epoch=30; history=12 ;;
  --mixed-hour) seconds=3600 ;;
  --trace-one) seconds=1 ;;
  *) exit 2 ;;
esac
[[ $# -le 3 ]] || exit 2
capture=${WF_SOAK_CAPTURE_WRITERS:-0}
case "$capture:$store:${3:-}" in
  0:*|1:sqlite:|1:sqlite:--quick) ;;
  *) echo "Use WF_SOAK_CAPTURE_WRITERS=1 only for SQLite restart drills" >&2; exit 2 ;;
esac
root=$(cd "$(dirname "$0")/../.." && pwd)
exec 9>/tmp/runwick-bench.lock
flock 9
mkdir -- "$out"
out=$(cd "$out" && pwd)
export PATH="$HOME/.dotnet:$PATH" DOTNET_NOLOGO=1
project="$root/tests/Runwick.Workloads"
dll="$out/bin/Runwick.Workloads.dll"
git -C "$root" rev-parse HEAD > "$out/commit"
git -C "$root" status --porcelain --untracked-files=normal > "$out/status"
# Keep the checks used at completion reproducible even if the checkout moves.
python3 --version > "$out/python-version"
jq --version > "$out/jq-version"
cp "$root/eng/bench-compare/"{wf-soak.jq,wf-soak-workers.py,wf-mixed-hour.jq,wf-soak.sh} "$out/"
(cd "$out" && sha256sum wf-soak.jq wf-soak-workers.py wf-mixed-hour.jq wf-soak.sh > validators.sha256)
dotnet --info > "$out/sdk"
# Child workers restart throughout the run. Freeze their binaries too.
if [[ -n ${WF22_DLL:-} ]]; then
  [[ -f $WF22_DLL && ${WF22_DLL##*/} == Runwick.Workloads.dll ]] || { echo "Invalid WF22_DLL" >&2; exit 2; }
  source_dir=$(realpath "$(dirname "$WF22_DLL")")
  [[ $out/ != "$source_dir/"* ]] || { echo "Keep evidence outside the workload directory" >&2; exit 2; }
  cp -a "$source_dir" "$out/bin"
  echo "$source_dir" > "$out/build-source"
else
  dotnet build "$project" -c Release -m:2 -o "$out/bin" 9>&- > "$out/build.log" 2>&1 || { tail -50 "$out/build.log" >&2; exit 1; }
fi
(cd "$out" && sha256sum bin/Runwick*.dll > binaries.sha256)
(cd "$out" && sha256sum bin/*.dll bin/*.deps.json bin/*.runtimeconfig.json > runtime.sha256)

container=""
cleanup() {
  if [[ -n $container ]]; then
    docker logs --tail 200 "$container" > "$out/server.log" 2>&1 || true
    docker rm -fv "$container" >/dev/null || true
  fi
}
trap cleanup EXIT
case "$store" in
  postgres)
    container=$(docker run -d -e POSTGRES_PASSWORD=pg -p 127.0.0.1::5432 postgres:18 -c max_connections=400)
    port=$(docker port "$container" 5432/tcp | cut -d: -f2)
    ready=(pg_isready -q -h 127.0.0.1 -U postgres)
    args=(--conn "Host=127.0.0.1;Port=$port;Username=postgres;Password=pg;Database=postgres" --db workflow_soak)
    ;;
  redis)
    image=redis:8.2
    if [[ ${3:-} == --mixed-hour || ${3:-} == --trace-one ]]; then image=redis:8.2-alpine; fi
    container=$(docker run -d -p 127.0.0.1::6379 "$image" redis-server --appendonly yes --appendfsync always \
      --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "")
    port=$(docker port "$container" 6379/tcp | cut -d: -f2)
    ready=(redis-cli ping)
    args=(--redis "127.0.0.1:$port")
    ;;
  sqlite) args=(--sqlite-dir "$out") ;;
esac
if [[ -n $container ]]; then
  docker inspect --format '{{.Image}} {{json .Args}}' "$container" > "$out/server"
  for _ in {1..60}; do
    if docker exec "$container" "${ready[@]}" >/dev/null 2>&1; then break; fi
    sleep 1
  done
  docker exec "$container" "${ready[@]}" >/dev/null
fi

timing=(--seconds "$seconds" --slots 4 --body-ms 10)
case "${3:-}" in
  --mixed-hour) workload=(--scenario c --arm mixed --steps 2 --producer-calls 8 --rate 4 --warmup-s 30 --drain-s 120) ;;
  --trace-one) workload=(--scenario c --arm wf --steps 2 --producer-calls 8 --rate 1 --warmup-s 0 --trace-one) ;;
  *)
    # Keep the canonical argument order checked by wf-soak.jq.
    workload=(--scenario soak)
    timing=(--seconds "$seconds" --epoch-s "$epoch" --slots 4 --body-ms 10 --checkpoints "$history" --pairs-per-s 1) ;;
esac
command=(dotnet "$dll" wf "${workload[@]}" --store "$store" "${args[@]}" "${timing[@]}" --out "$out/result.json")
uptime > "$out/load-start"
rc=0
if [[ $capture == 1 ]]; then
  "${command[@]}" > "$out/run.log" 2>&1 &
  controller=$!
  python3 -B "$root/eng/bench-compare/wf-soak-capture.py" "$out" "$controller" 9>&- > "$out/writer.log" 2>&1 &
  observer=$!
  wait "$controller" || rc=$?
else
  "${command[@]}" > "$out/run.log" 2>&1 || rc=$?
fi
uptime > "$out/load-end"
echo "$rc" > "$out/exit-code"
if [[ $capture == 1 ]]; then
  observed=0
  wait "$observer" || observed=$?
  echo "$observed" > "$out/writer-exit-code"
  if ((observed)); then echo "Incomplete SQLite writer observations, see $out/writer.log" >&2; fi
fi
if ((rc)); then tail -40 "$out/run.log" >&2; exit "$rc"; fi
(cd "$out" && sha256sum -c validators.sha256 && sha256sum --quiet -c runtime.sha256)
case "${3:-}" in
  --mixed-hour)
    jq -e '.completionClock == "settlement" and (.serverVersion | type == "string" and length > 0)' "$out/result.json"
    jq -e --arg store "$store" -f "$out/wf-mixed-hour.jq" "$out/result.json"
    exit ;;
  --trace-one)
    jq -e --arg store "$store" '.store == $store and .exitCode == 0 and .safety.pass and .reconcile.completed == 1
      and ([.trace[].event | select(. == "runwick.workflow.checkpoint")] | length) == 2
      and ([.trace[].event | select(. == "completionCommitted" or . == "finished" or . == "finishReplayed")] | length) == 1' "$out/result.json"
    exit ;;
esac
ledgers=("$out"/result.json.workers-*/epochs.jsonl)
[[ ${#ledgers[@]} == 1 && -s ${ledgers[0]} ]] || { echo "missing or ambiguous epoch ledger" >&2; exit 1; }
jq -e --arg store "$store" --argjson seconds "$seconds" --slurpfile ledger "${ledgers[0]}" \
  -f "$out/wf-soak.jq" "$out/result.json"
python3 "$out/wf-soak-workers.py" "${ledgers[0]}"
