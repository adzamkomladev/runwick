#!/usr/bin/env bash
# PostgreSQL WF22 B patch screen. Same published workload, change only Runwick.Postgres.dll.
# Usage: bash wf-checkpoint-pairs.sh BASE_PUBLISH_DIR CANDIDATE_DRIVER_DLL NEW_DIR control|screen|confirm [1|100]
set -euo pipefail
[[ $# == 4 || $# == 5 ]] || exit 2
steps=${5:-100}
[[ $steps == 100 || $steps == 1 ]] || exit 2
case "$4" in
  control|screen) rounds=5 ;;
  confirm) rounds=7 ;;
  *) exit 2 ;;
esac
root=$(cd "$(dirname "$0")/../.." && pwd)
mkdir -- "$3"
out=$(cd "$3" && pwd)
for arm in base candidate; do
  mkdir "$out/$arm"
  cp -a "$1/." "$out/$arm/"
done
if [[ $4 != control ]]; then cp "$2" "$out/candidate/Runwick.Postgres.dll"; fi
git -C "$root" rev-parse HEAD > "$out/commit"
git -C "$root" status --porcelain > "$out/status"
cd "$out"
sha256sum */*.dll > hashes
dotnet --info > runtime
echo "$4" > phase
exec 9>/tmp/runwick-bench.lock
flock 9
server=$(docker run --rm -d -e POSTGRES_PASSWORD=pg -p 127.0.0.1::5432 postgres:18 -c max_connections=400)
trap 'docker stop "$server" >/dev/null' EXIT
docker inspect --format '{{.Image}} {{json .Args}}' "$server" > server
port=$(docker port "$server" 5432/tcp | cut -d: -f2)
for _ in {1..120}; do
  if docker exec "$server" pg_isready -q -h 127.0.0.1 -U postgres; then break; fi
  sleep .5
done
docker exec "$server" pg_isready -q -h 127.0.0.1 -U postgres
echo 'phase,slots,round,arm,load1,completed,steps,stepsPerSec,checkpointP99Ms,claimP99Ms,runP99Ms,walBytesPerStep,authorityLost,serverVersion' > pairs.csv
for slots in 16 1; do
  n=64
  if ((slots == 1)); then n=12; fi
  if ((steps == 1)); then
    n=256
    if ((slots == 1)); then n=64; fi
  fi
  for ((round=1; round<=rounds; round++)); do
    arms=(base candidate)
    if ((round % 2 == 0)); then arms=(candidate base); fi
    for arm in "${arms[@]}"; do
      key="s$slots-$round-$arm"
      read -r load _ < /proc/loadavg
      dotnet "$arm/Runwick.Workloads.dll" wf --scenario b --producer-calls 8 --seed-callers 2 \
        --slots "$slots" --result-bytes 128 --arm wf --steps "$steps" --n "$n" --store postgres \
        --conn "Host=127.0.0.1;Port=$port;Username=postgres;Password=pg;Database=postgres" \
        --db rw_perf --out "$key.json" > "$key.log" 2>&1
      jq -er --arg phase "$4" --arg arm "$arm" --argjson round "$round" --argjson load "$load" \
        --argjson n "$n" --argjson steps "$steps" --argjson slots "$slots" '
        select(.store == "postgres" and .scenario == "b" and .arm == "wf" and .slots == $slots and
          .producerCalls == 8 and .seedCallers == 2 and .n == $n and .steps == $steps and .resultBytes == 128 and
          .exitCode == 0 and .drained == true and .safety.pass == true and .safety.authorityLost == 0 and
          .safety.seededWorkflowIdsMatched == true and .safety.observedCompleted == $n and .safety.storeCompleted == $n and
          .completed == $n and .committedSteps == $n * $steps and .latencies.checkpointMs.count == .committedSteps and
          .committedStepsPerSec > 0 and .serverVersion != null) |
        [$phase,.slots,$round,$arm,$load,.completed,.committedSteps,.committedStepsPerSec,.latencies.checkpointMs.p99,
          .latencies.claimMs.p99,.latencies["duration:completed"].p99,.storeCalls.walBytesPerStep,.safety.authorityLost,.serverVersion] |
        select(all(.[]; . != null)) | @csv' "$key.json" | tee -a pairs.csv
    done
  done
done
