#!/usr/bin/env bash
# Run from the repository root after a Debug solution build. Redis uses the
# harness AOF-always server; PostgreSQL uses Testcontainers unless overridden.
set -euo pipefail
case ${RUNWICK_TEST_STORES:-} in
  Postgres|Sqlite|Redis) ;;
  *) echo 'Set RUNWICK_TEST_STORES to one of Postgres, Sqlite, Redis' >&2; exit 2 ;;
esac
# A single-seed reproduction or an empty sweep cannot qualify a store lane.
if [[ -n ${RUNWICK_WF_SWEEP_SEED:-} || ! ${RUNWICK_WF_SWEEP_SEEDS:-100} =~ ^(3|100)$ ]]; then
  echo 'Workflow CI requires 3 or 100 race seeds and no single-seed override.' >&2
  exit 2
fi
out=$PWD/artifacts/workflows
mkdir -p "$out"
for project in "$RUNWICK_TEST_STORES" Contract Outbox AspNetCore Cli Dashboard; do
  trx=$out/$project.trx
  rm -f "$trx"
  filter='FullyQualifiedName~Workflow'
  if [[ $project == Sqlite ]]; then
    filter+='|FullyQualifiedName~Read_deadlines_interrupt_only_the_snapshot_that_registered_them'
  fi
  dotnet test "tests/Runwick.$project.Tests" -c Debug --no-build \
    --filter "$filter" --results-directory "$out" \
    --logger "trx;LogFileName=$project.trx"
  # VSTest exits successfully when a filter matches no cases. Require a real
  # pass in each assembly and every admission, scheduling and relay profile.
  python3 eng/check-workflow-trx.py "$trx" "$project" "$RUNWICK_TEST_STORES"
done
