#!/bin/bash
# 3 rounds, fixtures interleaved so drift hits every arm alike. One timing run at a time.
cd "$(dirname "$0")"; mkdir -p results
for round in 1 2; do
  for fx in f3 f4u f4v f4c f4k f4; do
    python3 run.py --arm $fx --fixture $fx --round $round --n 100000 --outdir results >> results/all.log 2>&1
  done
done
echo ALLDONE >> results/all.log
