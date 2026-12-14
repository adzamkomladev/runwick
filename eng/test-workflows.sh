#!/usr/bin/env bash
# Run from the repository root after a Debug solution build. Redis uses the
# harness AOF-always server; PostgreSQL uses Testcontainers unless overridden.
set -euo pipefail
case ${RUNWICK_TEST_STORES:-} in
  Postgres|Sqlite|Redis) ;;
  *) echo 'Set RUNWICK_TEST_STORES to one of Postgres, Sqlite, Redis' >&2; exit 2 ;;
esac
out=$PWD/artifacts/workflows
mkdir -p "$out"
for project in "$RUNWICK_TEST_STORES" Contract Outbox AspNetCore Cli Dashboard; do
  trx=$out/$project.trx
  rm -f "$trx"
  dotnet test "tests/Runwick.$project.Tests" -c Debug --no-build \
    --filter 'FullyQualifiedName~Workflow' --results-directory "$out" \
    --logger "trx;LogFileName=$project.trx"
  # VSTest exits successfully when a filter matches no cases. Require a real
  # pass in each assembly and every admission, scheduling and relay profile.
  python3 eng/check-workflow-trx.py "$trx" "$project" "$RUNWICK_TEST_STORES"
done
