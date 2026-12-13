#!/bin/bash
S=/tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf
for sha in a3eae039 47b94082 5f0acc4f fa65c7bf; do
  W=$S/bis-$sha
  git -C /root/work/Spindle worktree add --detach $W $sha >$S/logs14/wt-$sha.log 2>&1
  (cd $W && dotnet build tests/Runwick.Contract.Tests -c Debug >$S/logs14/build-$sha.log 2>&1; echo "build $sha exit $?" >>$S/logs14/summary.txt)
  for i in 1 2 3; do
    st=$(date +%s)
    (cd $W && RUNWICK_TEST_STORES=Sqlite timeout 150 dotnet test tests/Runwick.Contract.Tests --no-build -c Debug --filter "FullyQualifiedName~WorkflowRaceSweepContractTests.A_pause_racing_a_timer" >$S/logs14/run-$sha-$i.log 2>&1)
    ec=$?
    echo "$sha run$i exit $ec $(( $(date +%s)-st ))s" >>$S/logs14/summary.txt
  done
done
echo ALLDONE >>$S/logs14/summary.txt
