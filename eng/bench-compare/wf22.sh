#!/usr/bin/env bash
# WF22 workflow benchmark screens (docs/plans/durable-workflows-test-plan.md "Workload budgets"): alternating matched pairs, one fresh
# store per run, `uptime` before and after every run, raw JSON per run, then wf22-summary.py writes summary.md and summary.json.
#
# usage: eng/bench-compare/wf22.sh <postgres|sqlite|redis> <a|b|c|d|e|f|g> <pairs> [--quick|--sustained] [--evidence DIR]
#
#   a  ordinary jobs: control (v0.3.0 tag build) vs candidate with workflows unregistered vs registered but idle;
#      20,000 x 1 KiB drain and steady traffic, each at 16 and 64 slots. Repeat separately with WF22_EXTRA=--trace for pickup p99.
#   b  1 no-op inline step vs 1 no-op job, then 10 and 100 steps with 128-byte results     metric: jobs or workflows/s, committed steps/s
#   c  fixed-rate jobs, workflows and alternating mixed offers, no-op and 10 ms bodies      metric: completions/s, offer->completion p99
#   d  1,000 vs 100,000 parked runs, the same 100 due at once, random early signals        metric: timer due-to-claim p99 (store times)
#   e  resume after 1/10/100/1,000 checkpoints, keyed waves and 1 vs 10 archived tails    metric: signal->resume p99, bytes decoded
#   f  1 and 3 steps, two versions, alone vs 20 viewers + compare + collector              metric: throughput ratio, viewer p95/p99
#   g  150% of WF22_RATE, then 100%, one of two worker processes SIGKILLed and replaced      metric: recovery seconds, reconcile
#
# Arm order alternates every round (rotates for three or more arms). Every run ends with the safety checks (stuck eligible runs, orphan
# activations, lost committed effects, double resolutions); a failed check fails the run and shows in the summary.
#
# --sustained: C only, at least three fresh-store windows per arm, each with a 5 min warm-up and 15 min measurement.
# WF22_PRODUCER_CALLS: B–G default to 8 (set 2 for history). B, D, E and F use two seed callers.
# WF22_EXTRA=--listeners-off: F only. Repeat separately with the default listeners.
# Both profiles use worker settlement events for timing; only the default records spans and meters.
# --quick: smoke sizes (seconds, not a screen). Each invocation owns a private PostgreSQL 18 or Redis 8.2 AOF-always
# container unless WF22_PG or WF22_REDIS points to a dedicated benchmark server. SQLite uses a fresh file per run
# under WF22_SQLITE_DIR (default $TMPDIR).
#
# Environment: WF22_DLL (candidate Runwick.Workloads.dll, default this checkout's Release build), WF22_CONTROL_DLL (scenario a; default:
# build tag v0.3.0 in a detached git worktree at WF22_CONTROL_DIR, default ~/.cache/runwick-wf22/control-v0.3.0), WF22_RATE (a, c, g; default 200),
# WF22_SLOTS (default 16), WF22_EXTRA (extra args for every run). Runs take the shared bench lock /tmp/runwick-bench.lock per round.
set -uo pipefail
store=${1:?store}; scenario=${2:?scenario}; pairs=${3:?pairs}; shift 3
quick=0; sustained=0; evidence=""
while (($#)); do
  case $1 in
    --quick) quick=1 ;;
    --sustained) sustained=1 ;;
    --evidence) evidence=$2; shift ;;
    *) echo "unknown argument $1" >&2; exit 2 ;;
  esac
  shift
done
case $store in postgres|sqlite|redis) ;; *) echo "store must be postgres, sqlite or redis" >&2; exit 2 ;; esac
[[ $pairs =~ ^[1-9][0-9]*$ ]] || { echo "pairs must be a positive integer" >&2; exit 2; }
if ((sustained)) && [[ $scenario != c || $quick != 0 || $pairs -lt 3 ]]; then
  echo "--sustained requires scenario c, at least three rounds and no --quick" >&2
  exit 2
fi
read -ra extra <<< "${WF22_EXTRA:-}"
listeners=1
if [[ " ${extra[*]} " == *" --listeners-off "* ]]; then
  [[ $scenario == f ]] || { echo "--listeners-off requires scenario F" >&2; exit 2; }
  listeners=0
fi
traced=0
if [[ " ${extra[*]} " == *" --trace "* ]]; then traced=1; fi
if [[ $scenario == a && ( " ${extra[*]} " == *" --wf-registered "* || " ${extra[*]} " == *" --producer-calls "* ) ]]; then
  echo "scenario A fixes workflow registration by arm and uses 8 producer calls" >&2
  exit 2
fi
producer_calls=8
seed_callers=null
if [[ $scenario != a ]]; then
  producer_calls=${WF22_PRODUCER_CALLS:-8}
  if [[ ! $producer_calls =~ ^[1-9][0-9]*$ || " ${extra[*]} " =~ " --"(producer-calls|seed-callers)(=|" "|$) ]]; then
    echo "Use WF22_PRODUCER_CALLS to set the budget. The seeder profile is fixed." >&2
    exit 2
  fi
  if [[ $scenario == [bdef] ]]; then
    [[ $producer_calls != 1 ]] || { echo "Two seed callers require at least two producer calls." >&2; exit 2; }
    seed_callers=2
    extra+=(--seed-callers "$seed_callers")
  fi
  extra+=(--producer-calls "$producer_calls")
fi
here=$(cd "$(dirname "$0")" && pwd); root=$(cd "$here/../.." && pwd)
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" DOTNET_NOLOGO=1 DOTNET_gcServer=1
commit=$(git -C "$root" rev-parse --short HEAD)
evidence=${evidence:-$root/docs/reports/evidence/wf22/$commit/$store-$scenario-$(date -u +%Y%m%dT%H%M%SZ)}
mkdir -p "$evidence" || exit 2
if [[ -e $evidence/meta.json || -e $evidence/runs.jsonl || -e $evidence/plan.json ]]; then
  echo "evidence already exists: $evidence" >&2
  exit 2
fi
dll=${WF22_DLL:-$root/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll}
if [[ -z ${WF22_DLL:-} ]]; then
  dotnet build "$root/tests/Runwick.Workloads" -c Release >&2 || exit 2
fi
[[ -f $dll ]] || { echo "missing candidate: $dll" >&2; exit 2; }
rate=${WF22_RATE:-200}; slots=${WF22_SLOTS:-16}

# ---- store
started=""
cleanup() {
  if [[ -n $started ]]; then
    docker logs --tail 200 "$started" > "$evidence/server.log" 2>&1 || true
    docker rm -fv "$started" >/dev/null || true
  fi
}
trap cleanup EXIT
store_args=()
case $store in
  postgres)
    pg=${WF22_PG:-}
    if [[ -z $pg ]]; then
      started=$(docker run -d -e POSTGRES_PASSWORD=pg -p 127.0.0.1::5432 postgres:18 -c max_connections=400) || exit 2
      port=$(docker port "$started" 5432/tcp | cut -d: -f2) || exit 2
      pg="Host=127.0.0.1;Port=$port;Username=postgres;Password=pg;Database=postgres;Timeout=30;Command Timeout=300"
      ready=(pg_isready -q -h 127.0.0.1 -U postgres)
    fi
    store_args=(--conn "$pg") ;;
  redis)
    redis=${WF22_REDIS:-}
    if [[ -z $redis ]]; then
      started=$(docker run -d -p 127.0.0.1::6379 redis:8.2-alpine redis-server --appendonly yes --appendfsync always \
        --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "") || exit 2
      port=$(docker port "$started" 6379/tcp | cut -d: -f2) || exit 2
      redis="127.0.0.1:$port"
      ready=(redis-cli -e ping)
    fi
    store_args=(--redis "$redis") ;;
  sqlite) store_args=(--sqlite-dir "${WF22_SQLITE_DIR:-${TMPDIR:-/tmp}}") ;;
esac
if [[ -n $started ]]; then
  [[ $port =~ ^[1-9][0-9]*$ ]] || exit 2
  docker inspect --format '{{.Image}} {{json .Args}}' "$started" > "$evidence/server" || exit 2
  for _ in {1..120}; do
    docker exec "$started" "${ready[@]}" >/dev/null 2>&1 && break
    sleep .5
  done
  docker exec "$started" "${ready[@]}" >/dev/null || exit 2
fi

# ---- scenario a control: the v0.3.0 tag, built once in its own detached worktree
control_dll() {
  if [[ -n ${WF22_CONTROL_DLL:-} ]]; then echo "$WF22_CONTROL_DLL"; return; fi
  local dir=${WF22_CONTROL_DIR:-${XDG_CACHE_HOME:-$HOME/.cache}/runwick-wf22/control-v0.3.0}
  local out=$dir/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
  if [[ ! -f $out ]]; then
    mkdir -p "$(dirname "$dir")"
    [[ -d $dir ]] || git -C "$root" worktree add --detach "$dir" v0.3.0 >&2
    (cd "$dir" && dotnet build tests/Runwick.Workloads -c Release >&2 && dotnet build-server shutdown >&2)
  fi
  echo "$out"
}

# ---- tests: "name|baseline-arm|arm=dll-kind:args ..." (dll-kind: cand or ctrl; the first arm is the pair baseline)
tests=()
q() { if ((quick)); then echo "$1"; else echo "$2"; fi; }
case $scenario in
  a)
    ctrl=$(control_dll) || exit 1
    n=$(q 1000 20000); secs=$(q 10 60); srate=$(q 50 "$rate")
    for s in 16 64; do
      d="bench --mode drain --n $n --workers $s --calls 8"
      tests+=("drain-s$s|control|control=ctrl:$d unreg=cand:$d idle=cand:$d --wf-registered")
      st="bench --mode steady --rate $srate --seconds $secs --workers $s --calls 8"
      tests+=("steady-r$srate-s$s|control|control=ctrl:$st unreg=cand:$st idle=cand:$st --wf-registered")
    done ;;
  b)
    n=$(q 300 20000)
    b="wf --scenario b --slots $slots --result-bytes 128"
    tests+=("drain|job|job=cand:$b --arm job --n $n wf1=cand:$b --arm wf --steps 1 --n $n wf10=cand:$b --arm wf --steps 10 --n $(( n / 10 > 0 ? n / 10 : 1 )) wf100=cand:$b --arm wf --steps 100 --n $(( n / 100 > 0 ? n / 100 : 3 ))") ;;
  c)
    secs=$(q 8 300); warm=$(q 2 60); crate=$(q 30 "$rate")
    if ((sustained)); then secs=1200; warm=300; fi
    for body in 0 10; do
      c="wf --scenario c --slots $slots --rate $crate --seconds $secs --warmup-s $warm --body-ms $body --drain-s $(q 30 120)"
      tests+=("steady-r$crate-body$body|job|job=cand:$c --arm job wf=cand:$c --arm wf --steps 1 mixed=cand:$c --arm mixed --steps 1")
    done ;;
  d)
    small=$(q 200 1000); big=$(q 2000 100000)
    dd="wf --scenario d --slots $slots --due $(q 20 100) --lead-s $(q 10 30) --early-signals $(q 5 20)"
    tests+=("parked|p$small|p$small=cand:$dd --parked $small p$big=cand:$dd --parked $big") ;;
  e)
    e="wf --scenario e --slots $slots --result-bytes 128"
    if ((quick)); then
      tests+=("resume|k1|k1=cand:$e --checkpoints 1 --runs 20 k10=cand:$e --checkpoints 10 --runs 20 k100=cand:$e --checkpoints 100 --runs 5 k1000=cand:$e --checkpoints 1000 --runs 1")
    else
      tests+=("resume|k1|k1=cand:$e --checkpoints 1 --runs 200 k10=cand:$e --checkpoints 10 --runs 200 k100=cand:$e --checkpoints 100 --runs 100 k1000=cand:$e --checkpoints 1000 --runs 20")
    fi
    wave="$e --checkpoints 100 --runs $(q 2 20) --body-ms 10"
    tests+=("keyed|w32|w32=cand:$wave --fan-out 32 w100=cand:$wave --fan-out 100")
    archive="$e --checkpoints 10 --runs $(q 2 100)"
    tests+=("archive|a1|a1=cand:$archive --archived-tails 1 a10=cand:$archive --archived-tails 10") ;;
  f)
    n=$(q 1000 20000)
    f="wf --scenario f --arm wf --slots $slots --result-bytes 128"
    for steps in 1 3; do
      profile="$f --steps $steps --n $((n / steps))"
      tests+=("viewers-s$steps|alone|alone=cand:$profile viewers=cand:$profile --viewers 20 --poll-s $(q 1 5)")
    done ;;
  g)
    g="wf --scenario g --slots $slots --rate $(q 20 "$rate") --overload 1.5 --overload-s $(q 6 120) --recover-s $(q 12 240) --kill-at-s $(q 3 60) --restart-after-s $(q 2 5) --drain-s $(q 150 600)"
    tests+=("overload|g|g=cand:$g") ;;
  *) echo "scenario must be a..g" >&2; exit 2 ;;
esac

load() { echo "{\"uptime\": \"$(uptime | sed 's/"//g')\", \"loadavg\": \"$(cut -d' ' -f1-3 /proc/loadavg)\", \"cores\": $(nproc)}"; }
runs="$evidence/runs.jsonl"
# Record the planned arms before starting any worker. A truncated ledger can
# otherwise look like a complete screen, even if a whole arm never ran.
python3 - "${tests[@]}" > "$evidence/plan.json" <<'PY' || exit 2
import json, re, sys
plan = {}
for spec in sys.argv[1:]:
    name, base, args = spec.split("|", 2)
    arms = re.findall(r"(?:^| )([a-z0-9]+)=(?:cand|ctrl):", args)
    if not arms or arms[0] != base or len(set(arms)) != len(arms):
        sys.exit(f"invalid WF22 arms: {name}")
    plan[name] = arms
print(json.dumps(plan))
PY
# Include provider assemblies, since a store change need not change the workload DLL.
binaries=("$dll")
if [[ -n ${ctrl:-} ]]; then binaries+=("$ctrl"); fi
files=("$here/wf22.sh" "$here/wf22-summary.py" "$here/wf22_limits.py")
for bin in "${binaries[@]}"; do
  path=$(realpath "$bin") || exit 2
  files+=("$path")
  for assembly in "$(dirname "$path")"/Runwick*.dll; do
    if [[ -f $assembly ]]; then files+=("$assembly"); fi
  done
done
sha256sum "${files[@]}" | sort -u > "$evidence/sha256sums" || exit 2
dirty=false
git -C "$root" diff --quiet HEAD -- src tests eng/bench-compare Directory.Packages.props Directory.Build.props || dirty=true
cat > "$evidence/meta.json" <<EOF
{"store": "$store", "scenario": "$scenario", "pairs": $pairs, "quick": $quick, "commit": "$(git -C "$root" rev-parse HEAD)",
 "trackedInputsModified": $dirty, "candidateDll": "$dll", "controlDll": "${ctrl:-}", "host": "$(hostname)", "cores": $(nproc), "sdk": "$(dotnet --version)",
 "startedUtc": "$(date -u +%FT%TZ)", "rate": $rate, "slots": $slots, "sustained": $sustained, "producerCalls": $producer_calls, "seedCallers": $seed_callers, "traced": $traced, "listeners": $listeners}
EOF
exec 9>/tmp/runwick-bench.lock || exit 2
failed=0
for ((r = 1; r <= pairs; r++)); do
  flock 9 || exit 2
  for t in "${tests[@]}"; do
    IFS='|' read -r test base armspec <<< "$t"
    # split "name=kind:args name=kind:args" on the " name=" boundaries
    mapfile -t arms < <(sed -E 's/ ([a-z0-9]+)=(cand|ctrl):/\n\1=\2:/g' <<< "$armspec")
    k=${#arms[@]}
    for ((i = 0; i < k; i++)); do
      spec=${arms[$(( (i + r - 1) % k ))]}
      arm=${spec%%=*}; rest=${spec#*=}; kind=${rest%%:*}; args=${rest#*:}
      bin=$dll; [[ $kind == ctrl ]] && bin=$ctrl
      name="r$r-$test-$arm"; before=$(load)
      echo "$(date -u +%T) $store $scenario $name (load $(cut -d' ' -f1 /proc/loadavg))"
      # shellcheck disable=SC2086
      dotnet "$bin" $args "${store_args[@]}" --store "$store" --db "wf22_${scenario}_${arm}" "${extra[@]}" --out "$evidence/$name.json" > "$evidence/$name.log" 2>&1
      rc=$?
      ((rc)) && { failed=1; echo "  $name exit $rc"; }
      echo "{\"round\": $r, \"test\": \"$test\", \"arm\": \"$arm\", \"baseline\": \"$base\", \"file\": \"$name.json\", \"rc\": $rc, \"before\": $before, \"after\": $(load)}" >> "$runs"
    done
  done
  flock -u 9 || exit 2
done
python3 "$here/wf22-summary.py" "$evidence" || failed=1
echo "evidence: $evidence"
exit $failed
