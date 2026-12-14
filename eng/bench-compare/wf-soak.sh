#!/usr/bin/env bash
# P2 durability exercise, not a WF22 rate comparison.
# bash eng/bench-compare/wf-soak.sh postgres|sqlite|redis NEW_EVIDENCE_DIR [--quick]
# One independent store per invocation. Full: 24 h, 1,000 checkpoints
# before each restart. Quick: functional check only, no retention horizon.
set -euo pipefail
store=${1:?store}
out=${2:?new evidence directory}
case "$store" in postgres|redis|sqlite) ;; *) exit 2 ;; esac
case "${3:-}" in
  "") seconds=86400; epoch=900; history=1000 ;;
  --quick) seconds=60; epoch=30; history=12 ;;
  *) exit 2 ;;
esac
[[ $# -le 3 ]] || exit 2
root=$(cd "$(dirname "$0")/../.." && pwd)
mkdir -- "$out"
out=$(cd "$out" && pwd)
export PATH="$HOME/.dotnet:$PATH" DOTNET_NOLOGO=1
project="$root/tests/Runwick.Workloads"
dll="$out/bin/Runwick.Workloads.dll"
git -C "$root" rev-parse HEAD > "$out/commit"
git -C "$root" status --porcelain --untracked-files=normal > "$out/status"
dotnet --info > "$out/sdk"
# Child workers restart throughout the run. Freeze their binaries too.
dotnet build "$project" -c Release -m:2 -o "$out/bin" > "$out/build.log" 2>&1 || { tail -50 "$out/build.log" >&2; exit 1; }
sha256sum "$(dirname "$dll")"/Runwick*.dll > "$out/binaries.sha256"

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
    container=$(docker run -d -p 127.0.0.1::6379 redis:8.2 redis-server --appendonly yes --appendfsync always \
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

uptime > "$out/load-start"
rc=0
dotnet "$dll" wf --scenario soak --store "$store" "${args[@]}" --seconds "$seconds" --epoch-s "$epoch" \
  --slots 4 --body-ms 10 --checkpoints "$history" --pairs-per-s 1 --out "$out/result.json" > "$out/run.log" 2>&1 || rc=$?
uptime > "$out/load-end"
echo "$rc" > "$out/exit-code"
if ((rc)); then tail -40 "$out/run.log" >&2; exit "$rc"; fi
jq -e --arg store "$store" --argjson seconds "$seconds" '
  .store == $store and .scenario == "soak" and .exitCode == 0 and .safety.pass == true
  and .elapsedSeconds >= $seconds and .safety.liveActivations == 0
  and (.epochs | length) > 0 and .completedPairs == ([.epochs[].pairs] | add)
  and .safety.storeCompleted == .completedPairs + (.epochs | length)
  and (.checkpoints as $k | all(.epochs[]; .staleRefused == true and .attempts == $k + 3
    and .prefixBodies == $k and .disconnectedCheckpointSpans == 0 and .replayedPrefixBodies == 0
    and .pairs > 0 and .ordinaryBodies == .pairs and .workflowBodies == 2 * .pairs and .reexecuted == 0
    and .cleanupBatches > 0 and .checkpointSpans > 0))
  and (if $seconds == 86400 then .fullProfile == true and .firstDetailExpired == true
    and .firstRemainingRecords == 0 and .checkpoints == 1000 and (.epochs | length) >= 2 else .fullProfile == false end)
' "$out/result.json"
