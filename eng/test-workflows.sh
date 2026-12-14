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
  # pass in each assembly and the one-slot proof in the provider assembly.
  python3 - "$trx" "$project" "$RUNWICK_TEST_STORES" <<'PY'
import sys
import xml.etree.ElementTree as ET

path, project, store = sys.argv[1:]
results = ET.parse(path).findall(".//{*}UnitTestResult")
passed = [r.attrib["testName"] for r in results if r.get("outcome") == "Passed"]
if not passed:
    sys.exit(f"{store}/{project}: no workflow cases passed")
if project == store and not any("First_proof_charge_survives_a_killed_worker" in name for name in passed):
    sys.exit(f"{store}: missing first proof")
print(f"{store}/{project}: {len(passed)} passed of {len(results)} workflow cases")
PY
done
