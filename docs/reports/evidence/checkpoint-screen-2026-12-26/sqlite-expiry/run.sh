#!/usr/bin/env bash
# Run only from a new evidence location. No builds are performed here.
set -euo pipefail
s=$(cd "$(dirname "$0")" && pwd)
kind=${1:?check, control, screen or confirm}
case "$kind" in
  check) action=check; rounds=1; histories=(0 1000);;
  control|screen) action=measure; rounds=5; histories=(150000 0);;
  confirm) action=measure; rounds=7; histories=(150000 0);;
  *) exit 2;;
esac
export LC_ALL=C DOTNET_PROCESSOR_COUNT=2
if [[ $action == measure ]]; then exec 9>/tmp/runwick-bench.lock; flock 9; fi
out=${2:?new output directory}
blocks=${3:-1}
[[ $blocks == 1 || (($blocks == 20 || $blocks == 200) && $action == measure) ]]
# Extra observations for the two small-store latency guards only.
if [[ $blocks == 200 ]];then histories=(0);fi
mkdir "$out"; out=$(realpath "$out")
echo "$blocks" >"$out/blocks"
: > "$out/order.log"
dotnet --version > "$out/sdk"
cd "$s/arms"
sha256sum --quiet -c "$s/arms.sha256"
cp "$s/arms.sha256" "$out/"
run(){
  local a=$1 label=$2 phase=$3
  if [[ $kind == control ]]; then a=before; fi
  export EXPIRY_OUT="$out/$label.json" EXPIRY_ACTION="$phase"
  echo "$(date -u +%FT%TZ) $a $label" | tee -a "$out/order.log"
  uptime >>"$out/load"
  dotnet "$a/Runwick.Sqlite.Tests.dll" -class Runwick.Sqlite.Tests.SqliteExpiryMeasurement > "$out/$label.log" 2>&1 || { tail -32 "$out/$label.log"; exit 1; }
  if [[ $phase == seed ]];then test -s "$EXPIRY_FIXTURE";else test -s "$EXPIRY_OUT";fi
}
for n in "${histories[@]}"; do
  export EXPIRY_HISTORY=$n EXPIRY_FIXTURE="$out/$n.db"
  run before "$n-seed" seed
  (cd "$out"; sha256sum "$n.db" > "$n.sha256")
  for ((i=1;i<=rounds;i++)); do
    for ((j=1;j<=blocks;j++)); do
      arms=(before after)
      if (((i+j)%2==1));then arms=(after before);fi
      label="$n-$i"
      if ((blocks>1));then label="$label-$j";fi
      for a in "${arms[@]}"; do run "$a" "$label-$a" "$action";done
    done
  done
  for a in before after;do run "$a" "$n-counts-$a" counts; done
  (cd "$out"; sha256sum --quiet -c "$n.sha256")
done
sha256sum --quiet -c "$s/arms.sha256"
if [[ $kind != check ]];then python3 -B "$s/summarize.py" "$kind" "$out" > "$out/results.json";jq .summary "$out/results.json";fi
