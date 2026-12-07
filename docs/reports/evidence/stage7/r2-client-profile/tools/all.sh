#!/bin/bash
S=$(dirname $0)
declare -A A=( [c1]="--mode enqueue --n 4000 --workers 16 --calls 1 --warmup-jobs 300" [c16]="--mode enqueue --n 24000 --workers 16 --calls 16 --warmup-jobs 300" [bulk]="--mode bulk --n 80000 --workers 16 --calls 1 --batch-items 100" [drain16]="--mode drain --n 12000 --workers 16 --calls 1 --max-seconds 300" )
for tool in counters trace wire perf; do for k in c1 c16 bulk drain16; do
  python3 $S/drive.py $k $tool --delay 4 --dur 8 -- ${A[$k]}
  sleep 3
done; done
echo ALLDONE
