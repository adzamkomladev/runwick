#!/usr/bin/env bash
# Usage: bash redis-checkpoint-pairs.sh BASE_PUBLISH_DIR CANDIDATE_DRIVER_DLL NEW_DIR control|screen|confirm
# Primary measure: committed steps/s at 16 slots. Check serial saves, claims and renewals separately.
set -euo pipefail
[[ $# == 4 ]] || exit 2
case "$4" in
  control|screen) rounds=5 ;;
  confirm) rounds=7 ;;
  *) exit 2 ;;
esac
mkdir -- "$3"
out=$(cd "$3" && pwd)
for arm in base candidate; do
  mkdir "$out/$arm"
  cp -a "$1/." "$out/$arm/"
done
if [[ $4 != control ]]; then cp "$2" "$out/candidate/Runwick.Redis.dll"; fi
git -C "$(dirname "$0")" rev-parse HEAD > "$out/commit"
cd "$out"
sha256sum */*.dll > hashes
dotnet --info > runtime
exec 9>/tmp/runwick-bench.lock
flock 9
server=$(docker run --rm -d -p 127.0.0.1::6379 redis:8.2-alpine redis-server --appendonly yes --appendfsync always \
  --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "")
trap 'docker stop "$server" >/dev/null' EXIT
docker inspect --format '{{.Image}} {{json .Args}}' "$server" > server
port=$(docker port "$server" 6379/tcp)
for _ in {1..120}; do
  if docker exec "$server" redis-cli -e ping | grep -q PONG; then break; fi
  sleep .5
done
docker exec "$server" redis-cli -e ping | grep -q PONG
echo 'phase,profile,round,arm,load1,completed,steps,stepsPerSec,checkpointP99Ms,claimP99Ms,runP99Ms,aofBytesPerStep,authorityLost,serverVersion,renewed,renewCalls,renewHeldMaxMs,renewWaitMaxMs,saveReplies,evalsha,delayedFsync' > pairs.csv
for profile in parallel serial renewal; do
  case $profile in
    parallel) slots=16 n=30 body=0 ;;
    serial) slots=1 n=6 body=0 ;;
    renewal) slots=16 n=16 body=130 ;;
  esac
  for ((i=1; i<=rounds; i++)); do
    arms=(base candidate)
    if ((i % 2 == 0)); then arms=(candidate base); fi
    for arm in "${arms[@]}"; do
      run="$profile-$i-$arm"
      read -r load _ </proc/loadavg
      date -u "+%T $run"
      dotnet "$arm/Runwick.Workloads.dll" wf --scenario b --producer-calls 8 --seed-callers 2 \
        --slots "$slots" --arm wf --steps 100 --n "$n" --body-ms "$body" --lease-seconds 40 \
        --result-bytes 128 --store redis --redis "$port" --redis-probe --out "$run.json" >"$run.log" 2>&1
      jq -er --arg phase "$4" --arg profile "$profile" --arg arm "$arm" --argjson i "$i" --argjson n "$n" --argjson load "$load" '
        [.latencies | to_entries[] | select(.key | startswith("redis:Renewal:"))] as $renew |
        [$renew[] | select(.key | endswith(":slotHeldMs")) | .value] as $held |
        [$renew[] | select(.key | endswith(":slotWaitMs")) | .value] as $wait |
        select(.safety.pass and .drained and .completed == $n and .committedSteps == $n*100
          and .safety.authorityLost == 0 and .storeCalls.scriptUsec > 0
          and ($profile != "renewal" or (.safety.renewed >= $n and ($held|length)>0 and ($wait|length)>0))) |
        [$phase,$profile,$i,$arm,$load,.completed,.committedSteps,.committedStepsPerSec,
         .latencies.checkpointMs.p99,.latencies.claimMs.p99,.latencies["duration:completed"].p99,
         .storeCalls.aof_current_sizePerStep,.safety.authorityLost,.serverVersion,.safety.renewed,
         ([$held[].count]|add // 0),([$held[].max]|max),([$wait[].max]|max),
         (.counters["redis:answered:wf_save_plain"] // 0),.storeCalls["calls:evalsha"],.storeCalls.aof_delayed_fsync] | @csv' "$run.json" >> pairs.csv
    done
  done
done
