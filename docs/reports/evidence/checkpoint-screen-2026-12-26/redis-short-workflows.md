# Redis experiments for short workflows

These changes apply independently to the development snapshot based on `f788acb6`. Each directory was populated from the same 1,060 source files. The [observations](redis-short-workflows.json) include digests of the source manifest, scripts, compiled drivers, test results and patches. Compilation paths differ between the two experiments. Compare each candidate to its own baseline.

## Read the lease fields once

The [activation change](redis-activation-logic.patch) leaves the workflow decision in the client and the guards inside the commit script. Each lease check now asks for `state`, `attempt` and `lease` in one HMGET. These guards run before any writes enter the script overlay. A replay read also asks for the run owner and its job together. The server still checks for a running job, the exact attempt and an expiry strictly after its own decision time. A stale or incomplete lease cannot authorize a checkpoint or replay.

A [command trace](redis-activation-probe.patch) recorded one completed workflow with a single invocation of its one step. The table covers Redis operations inside the workflow commit scripts on that activation's job hash. The claim preflight, worker reservation and Begin fall outside the count.

| Commit | Original full job reads | Candidate full job reads | Candidate three-field reads |
| --- | ---: | ---: | ---: |
| Claim | 1 | 0 | 1 |
| Checkpoint | 1 | 0 | 1 |
| Finish | 2 | 1 | 1 |

The remaining full read belongs to the staged job completion, which still checks the lease token and worker and writes the finish receipt. There are four hash commands in each case. The saving comes from how much job data Redis copies into Lua. The number of network round trips and durable commits is unchanged. The [regression test](redis-activation-tests.patch) adds an unrelated 64 KiB usage field and checks command selection during claim, save and replay. It also checks missing and invalid lease fields while the run owner and revision continue to match.

## Omit unused job helpers from workflow reads

The separate [reader change](redis-read-frame-logic.patch) leaves the complete read gate and workflow script in place. Only the read-only workflow script omits `jobs.lua`. Its source shrinks from 93,067 to 49,062 bytes. The omitted code includes 38 top-level Lua function declarations and the construction of three lookup tables for compact receipts. Redis caches the compiled script. The source reduction therefore does not represent per-request network savings.

The [reader tests](redis-read-frame-tests.patch) compare the old and new replies for a live owner, an expired lease, a missing value beside a binary result, owner activity, a pending write, wrong store identity, closed mode, maintenance, incompatible epoch and incompatible layout. The clock comes from two independent Redis TIME calls. The comparison allows it to differ.

## What passed

On Redis 8.2.13 with AOF always, the lease-field change passed 231 selected workflow cases with no skips. The reader change passed 72 selected cases with no skips. Both selections included the provider interruption suite, ownership loss, renewal observations and a restart after a forced kill. Their test coverage overlaps. Counts are separate from the focused checks.

Both structural assertions failed on the corresponding original driver before passing on the candidate. A first attempt to check the original reader never entered the test because its Redis assembly fixture had no working connection. The explicit private address fixed the setup.

## Repeat the checks

Use a separate fresh copy of the development tree for each experiment. Set `EVIDENCE` to the absolute path containing the patches. Each selection needs a private Redis 8.2 server with AOF always. The following commands run from the root of a private checkout.

```sh
set -eu
server=$(docker run --rm -d -p 127.0.0.1::6379 redis:8.2 redis-server \
  --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no \
  --maxmemory-policy noeviction --aof-load-truncated no --save "")
trap 'docker stop "$server" >/dev/null' EXIT
export RUNWICK_TEST_REDIS=$(docker port "$server" 6379/tcp)
test -n "$RUNWICK_TEST_REDIS"
docker exec "$server" redis-cli PING
project=tests/Runwick.Redis.Tests
dotnet restore "$project" --locked-mode
```

For the activation trace, apply only the diagnostic patch first. It writes the command names to a file selected by the caller. Run this probe only against a private instance. MONITOR also receives other commands issued on that Redis instance.

```sh
trace=$(mktemp -d)
git apply "$EVIDENCE/redis-activation-probe.patch"
RW_RX_PROBE="$trace/before" dotnet test "$project" -c Release --no-restore \
  --filter 'FullyQualifiedName~Single_activation_lease_probe'
git apply "$EVIDENCE/redis-activation-logic.patch"
RW_RX_PROBE="$trace/after" dotnet test "$project" -c Release --no-restore \
  --filter 'FullyQualifiedName~Single_activation_lease_probe'
cat "$trace/before" "$trace/after"
git apply -R "$EVIDENCE/redis-activation-probe.patch"
git apply "$EVIDENCE/redis-activation-tests.patch"
dotnet test "$project" -c Release --no-restore \
  --filter 'FullyQualifiedName~RedisWorkflow&FullyQualifiedName!~WorkflowAnalysisTests&FullyQualifiedName!~WorkflowTelemetryTests'
```

For the reader change, start with the unchanged snapshot.

```sh
git apply "$EVIDENCE/redis-read-frame-logic.patch" "$EVIDENCE/redis-read-frame-tests.patch"
dotnet test "$project" -c Release --no-restore \
  --filter 'FullyQualifiedName~RedisWorkflowTests|FullyQualifiedName~RedisWorkflowIndexTests|FullyQualifiedName~RedisWorkflowSafetyTests|FullyQualifiedName~RedisWorkflowFaultTests|FullyQualifiedName~Workflow_read_has_the_read_gate|FullyQualifiedName~Workflow_read_matches_the_full'
```

## Decision required before adoption

Screen each driver separately. The primary metric is completed one-step workflows per second with 16 slots, eight producer calls, two seed callers and 128-byte step results. Use the same Redis 8.2 image and AOF always. Start with five alternating identical-build pairs. Require stable control measurements before judging a 5% regression. Screen with five alternating pairs and confirm with seven fresh pairs. Keep only a repeatable gain of at least 10% with all safety measures intact.

Check the single-slot rate, claim and checkpoint p99, renewal wait and hold, remaining lease margin, and the p99 of ordinary job completion while workflows use the same queue. Keep ordinary jobs and workflows separate in the latency report. Reject an improvement that costs more than 5% on any guard. Any missing ID, lost committed work, old-owner write, repeated saved body or unresolved attempt disqualifies the run. The structural checks here establish no throughput or latency verdict.
