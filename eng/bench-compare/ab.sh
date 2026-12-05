#!/usr/bin/env bash
# A/B of two Runwick builds on the comparison workloads, alternating builds within each test and round
# (order flipped every round), with a load snapshot per run. Summarize with summarize.py.
# Usage: eng/bench-compare/ab.sh <a-Runwick.Workloads.dll> <b-Runwick.Workloads.dll> <out-dir>
#   BENCH_ROUNDS (default 3), BENCH_N (drain jobs, default 20000), BENCH_SECONDS (steady, default 60),
#   BENCH_TESTS (subset of "enqueue-c1 enqueue-c16 drain-w16 steady-100", default those four; also "bulk" and "drain-w1").
#   a is labelled "main", b "prototype".
#   BENCH_STORE (postgres, redis or sqlite, default postgres), BENCH_TRACE=1 to capture store phase timings.
#   BENCH_REDIS (redis address, default 127.0.0.1:56392). BENCH_CONTAINER: the store container whose cgroup CPU is read over each
#   measured window (default bench-pg for postgres, bench-redis for redis, none for sqlite).
#   BENCH_STEADY_CALLS (default 1, set above 1 for open-loop arrivals).
#   BENCH_ENQUEUE_N overrides both enqueue sizes (defaults 2000 at one caller and 10000 at 16 callers).
#   BENCH_START_ROUND (default 1) resumes a block at that round.
#   BENCH_EXTRA extra bench args for every run (e.g. "--batch-items 1000").
#   BENCH_WARMUP_JOBS warms the producer in the same enqueue process before measuring (default 0).
set -euo pipefail
a="$1"; b="$2"; out="$3"; mkdir -p "$out"
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" DOTNET_NOLOGO=1
rounds="${BENCH_ROUNDS:-3}"; n="${BENCH_N:-20000}"; secs="${BENCH_SECONDS:-60}"
steady_calls="${BENCH_STEADY_CALLS:-1}"
enqueue_one="${BENCH_ENQUEUE_N:-2000}"; enqueue_many="${BENCH_ENQUEUE_N:-10000}"
store="${BENCH_STORE:-postgres}"
bench_args=(--store "$store")
if [[ $store == redis ]]; then bench_args+=(--redis "${BENCH_REDIS:-127.0.0.1:56392}"); fi
case "$store" in postgres) container=bench-pg ;; redis) container=bench-redis ;; *) container="" ;; esac
container="${BENCH_CONTAINER-$container}"
if [[ -n "$container" ]]; then
  export RUNWICK_BENCH_STORE_CGROUP="/sys/fs/cgroup/system.slice/docker-$(docker inspect -f '{{.Id}}' "$container").scope"
fi
if [[ -n "${BENCH_EXTRA:-}" ]]; then read -ra extra <<< "$BENCH_EXTRA"; bench_args+=("${extra[@]}"); fi
if [[ "${BENCH_TRACE:-0}" == 1 ]]; then bench_args+=(--trace); fi
if [[ -n "${BENCH_WARMUP_JOBS:-}" ]]; then bench_args+=(--warmup-jobs "$BENCH_WARMUP_JOBS"); fi
snap() { echo "{\"cores\": $(nproc), \"load\": \"$(cut -d' ' -f1-3 /proc/loadavg)\", \"top\": $(ps -eo pcpu=,comm= --sort=-pcpu | head -5 | python3 -c 'import sys,json; print(json.dumps([" ".join(l.split()) for l in sys.stdin]))')}"; }
one() { # round test variant dll args...
  local r="$1" t="$2" v="$3" dll="$4"; shift 4
  local before; before="$(snap)"; local name="r$r-$t-$v"
  echo "$(date -u +%H:%M:%S) $name (load $(cut -d' ' -f1 /proc/loadavg))"
  dotnet "$dll" bench "${bench_args[@]}" --db "bench_ab_$v" "$@" --out "$out/$name.json" > "$out/$name.log" 2>&1 || echo "  $name failed"
  echo "{\"before\": $before, \"after\": $(snap)}" > "$out/$name.load.json"
}
for ((r = ${BENCH_START_ROUND:-1}; r <= rounds; r++)); do
  for t in "enqueue-c1|--mode enqueue --n $enqueue_one --calls 1" "enqueue-c16|--mode enqueue --n $enqueue_many --calls 16" \
           "drain-w16|--mode drain --n $n --workers 16 --calls 8" "steady-100|--mode steady --rate 100 --seconds $secs --workers 16 --calls $steady_calls" \
           "bulk|--mode bulk --n 20000 --calls 1" "drain-w1|--mode drain --n 3000 --workers 1 --calls 8"; do
    [[ " ${BENCH_TESTS:-enqueue-c1 enqueue-c16 drain-w16 steady-100} " == *" ${t%%|*} "* ]] || continue
    if ((r % 2)); then order="a b"; else order="b a"; fi
    for v in $order; do
      dll="$a"; [[ $v == b ]] && dll="$b"
      # shellcheck disable=SC2086
      one "$r" "${t%%|*}" "$v" "$dll" ${t#*|}
    done
  done
done
python3 "$(dirname "$0")/summarize.py" "$out"
