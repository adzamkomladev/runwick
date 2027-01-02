#!/usr/bin/env bash
# Usage: bash wf-alignment-pairs.sh sqlite|redis BASE_DIR CANDIDATE_DRIVER_DLL NEW_DIR control|screen|confirm [--sparse] [--replace=N]
# Short WF22 F screen. Primary measure is Compare p95. This cannot qualify a release.
set -euo pipefail
[[ $# -ge 5 ]] || exit 2
case "$1" in
  sqlite) provider=Sqlite ;;
  redis) provider=Redis ;;
  *) exit 2 ;;
esac
case "$5" in
  control|screen) rounds=5 ;;
  confirm) rounds=7 ;;
  *) exit 2 ;;
esac
n=1000
first=1
for flag in "${@:6}"; do
  case $flag in
    --sparse)
      # Compare only needs older completions above 1,000 runs per version.
      [[ $1 == sqlite ]] || exit 2
      n=6000 ;;
    --replace=[1-7])
      # Preserve arm order when repeating an invalid pair in a new directory.
      first=${flag#*=}
      ((first <= rounds)) || exit 2
      rounds=$first ;;
    *) exit 2 ;;
  esac
done
mkdir -- "$4"
out=$(cd "$4" && pwd)
for arm in base candidate; do
  mkdir "$out/$arm"
  cp -a "$2/." "$out/$arm/"
done
if [[ $5 != control ]]; then
  cp "$3" "$out/candidate/Runwick.$provider.dll"
  if [[ $n == 6000 ]]; then cp "$(dirname "$3")/Runwick.dll" "$out/candidate/"; fi
fi
sha256sum "$0" > "$out/runner.sha256"
git -C "$(dirname "$0")" rev-parse HEAD > "$out/commit"
cd "$out"
sha256sum */*.dll > hashes
dotnet --info > runtime
exec 9>/tmp/runwick-bench.lock
flock 9
if [[ $1 == redis ]]; then
  server=$(docker run --rm -d -p 127.0.0.1::6379 redis:8.2-alpine redis-server --appendonly yes --appendfsync always \
    --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "")
  trap 'docker stop "$server" >/dev/null' EXIT
  docker inspect --format '{{.Image}} {{json .Args}}' "$server" > server
  store_args=(--redis "$(docker port "$server" 6379/tcp)")
  for _ in {1..120}; do
    if docker exec "$server" redis-cli -e ping | grep -q PONG; then break; fi
    sleep .5
  done
  docker exec "$server" redis-cli -e ping | grep -q PONG
else
  store_args=(--sqlite-dir "$out")
fi
export DOTNET_gcServer=1
echo 'store,phase,round,arm,load1,start,version,completed,perSec,compareCount,compareP95,compareP99,listP95,detailP95,claimP99,checkpointP99,managementReads,valid,sha256' > pairs.csv
failed=0
for ((i=first; i<=rounds; i++)); do
  arms=(base candidate)
  if ((i % 2 == 0)); then arms=(candidate base); fi
  for arm in "${arms[@]}"; do
    run="r$i-$arm"
    read -r load _ </proc/loadavg
    date -u "+%T $1 $5 $run"
    rc=0
    dotnet "$arm/Runwick.Workloads.dll" wf --scenario f --arm wf --steps 1 --n "$n" --result-bytes 128 \
      --slots 16 --producer-calls 8 --seed-callers 2 --viewers 20 --poll-s 1 --store "$1" --db wf22_f_align \
      "${store_args[@]}" --out "$run.json" >"$run.log" 2>&1 || rc=$?
    sha256sum "$run.json" >> sha256sums
    read -r hash _ < <(sha256sum "$run.json")
    jq -r --argjson n "$n" --arg phase "$5" --arg arm "$arm" --arg hash "$hash" --argjson round "$i" --argjson load "$load" --argjson rc "$rc" '
      [.store,$phase,$round,$arm,$load,.startedUtc,.serverVersion,.completed,.completionsPerSec,
       .viewers.calls.compare.count,.viewers.calls.compare.p95,.viewers.calls.compare.p99,.viewers.calls.list.p95,.viewers.calls.detail.p95,
       .latencies.claimMs.p99,.latencies.checkpointMs.p99,.latencies["history.read.duration:management,ok"].count,
       ($rc==0 and .safety.pass and .completed==$n and .viewers.complete and .viewers.calls.compare.count>0),$hash] | @csv' "$run.json" >> pairs.csv
    if ! tail -1 pairs.csv | grep -q ',true,'; then failed=1; fi
  done
done
sha256sum -c --quiet hashes sha256sums
exit "$failed"
