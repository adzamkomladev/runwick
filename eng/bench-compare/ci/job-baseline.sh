#!/usr/bin/env bash
# Compare two frozen Release trees using this checkout's CI driver. Pass the same tree twice for A/A.
# bash job-baseline.sh pg|redis|sqlite BASE_ROOT HEAD_ROOT NEW_DIR [8]
set -euo pipefail
[[ $# == 4 || $# == 5 ]] || exit 2
case "$1" in pg|redis|sqlite) ;; *) exit 2 ;; esac
for root in "$2" "$3"; do
  test -s "$root/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll"
done
args=()
if [[ $# == 5 ]]; then args=(--producer-calls "$5"); fi
tests=enqueue-c1,enqueue-c16,enqueue-c64,bulk,bulk-100,drain-w1,drain-w16,drain-w64,steady-100,steady-500
rounds=${JOB_ROUNDS:-5}
[[ $rounds == 5 || $rounds == 7 ]] || exit 2
if [[ ${JOB_BULK_PAIR:-0} == 1 ]]; then
  [[ $1 == pg && ${JOB_CLAIMS_PAIR:-0} == 0 ]] || exit 2
  tests=bulk-1,bulk-100,bulk
elif [[ ${JOB_CLAIMS_PAIR:-0} == 1 ]]; then
  tests=drain-w1,drain-w16,drain-w64,steady-100,steady-500
  args+=(--claims-pair)
fi
if [[ ${JOB_LONG_BULK:-0} == 1 ]]; then
  [[ ${JOB_BULK_PAIR:-0} == 1 ]] || exit 2
  args+=(--long-bulk)
fi
mkdir -- "$4"
exec 9>/tmp/runwick-bench.lock
flock 9
server=
cleanup() {
  if [[ -n $server ]]; then docker stop "$server" >/dev/null; fi
}
trap cleanup EXIT
# The CI sampler uses fixed ports and names. A conflict must fail before the workload resets the store.
# In a fresh-store comparison the driver owns each disposable server instead.
case "${JOB_FRESH_STORES:-0}:$1" in
  1:pg|1:redis) args+=(--fresh-stores) ;;
  0:sqlite|1:sqlite) ;; # the workload already creates a fresh file for every cell
  0:pg)
    server=$(docker run --rm -d --name bench-pg -p 127.0.0.1:55499:5432 -e POSTGRES_PASSWORD=pg postgres:18)
    probe=(pg_isready -q -U postgres -h 127.0.0.1) ;;
  0:redis)
    server=$(docker run --rm -d --name bench-redis -p 127.0.0.1:56392:6379 redis:8.2-alpine redis-server \
      --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "")
    probe=(redis-cli ping) ;;
  *) exit 2 ;;
esac
if [[ -n $server ]]; then
  for _ in {1..120}; do
    if docker exec "$server" "${probe[@]}" >/dev/null 2>&1; then break; fi
    sleep .5
  done
  docker exec "$server" "${probe[@]}"
fi
python3 "$(dirname "$0")/run.py" --workload normal --system "runwick-$1" --base-root "$2" --head-root "$3" \
  --rounds "$rounds" --scale 1 --payload-bytes 1024 --out "$4" "${args[@]}" \
  --tests "$tests"
python3 "$(dirname "$0")/job_pairs.py" "$4" "$tests" "$rounds"
