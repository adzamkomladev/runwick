# Provider regression checks, 27 December 2026

The Linux runs exposed a Redis Cluster availability bug and three timing assumptions in tests. All counts below are development evidence.

## When another Redis primary goes quiet

The [two-application test](../../tests/Runwick.Redis.Tests/RedisClusterTests.cs) puts each application on a different primary. Pausing one should leave the other available when full coverage is disabled. The second application refused a dispatch with `store_authority_unverified` in Release. Five isolated reruns passed. On [diagnostic repetition 27](evidence/checkpoint-screen-2026-12-26/cluster-renewal.json), the dispatch started 539 ms after the second application’s two-second lease had expired. Refusing that write was correct.

Pausing the peer before the first recheck reproduced the failure. In this trace the healthy application owns slot 13034. The clock is UTC.

| Time | Event |
| --- | --- |
| 18:41:20.667 | Initial verification succeeds. The lease lasts through 18:41:22.667. |
| 18:41:20.850 | The unrelated primary is paused. |
| 18:41:21.169 | The healthy owner starts its first recheck. |
| 18:41:22.169 | Two voters agree. The silent node consumed the one-second vote timeout. |
| 18:41:22.170 | The client waits for a new admin connection, which rediscovers the cluster. |
| 18:41:22.673 | Dispatch is refused. |
| 18:41:22.712 | The peer is unpaused. |
| 18:41:22.743 | The admin connection becomes usable. |

[Authority verification](../../src/Runwick.Redis/Store/RxAuthority.cs) now transfers the checked connection to the [new generation](../../src/Runwick.Redis/Store/RxClient.cs) after the owner, persistence, history and invalidation checks succeed. An unsuccessful probe still closes. The generation owns an adopted connection even if it is disposed before its next recheck. Lease duration, required majority and command fencing are unchanged.

A new test directly drives the first two verifications with an unrelated owner silent. It requires the same owner, two agreeing voters and a renewal before the original expiry. Before the fix renewal was 4,072 ms late. It passed five consecutive runs after the fix. The original two-application test passed eight more runs.

The [vote tests](../../tests/Runwick.Redis.Tests/RedisAuthorityVoteTests.cs) also cover a separate issue. The old majority path ignored an explicit warning or alternate owner if two other nodes agreed. The decision now closes authority immediately on either kind of evidence. A silent third voter still permits renewal by a clean majority.

### Cluster fixture startup

The first combined run passed 36 of 37 cases. One container failed to answer its first PING before any authority check. The original logs cannot identify the cause. Forcing command ports 20768 and 30768 reproduced that timeout because the first node uses 30768 for its bus. The [fixture](../../tests/Runwick.Redis.Tests/ClusterSet.cs) now reserves disjoint port pairs inside the process. A timeout includes the node, last reply, container status and recent Redis logs. Repeating the injected collision showed the bind failure. Other processes may still race for a port before Redis binds it. All 37 cases passed on the next combined run.

```sh
dotnet test tests/Runwick.Redis.Tests -c Release --filter 'FullyQualifiedName~RedisAuthorityVoteTests|FullyQualifiedName~RedisClusterTests|FullyQualifiedName~RedisSentinelTests|FullyQualifiedName~RedisHaGapsTests'
```

This command uses Docker and the suite’s `RUNWICK_TEST_REDIS` server with AOF always. Use an isolated test instance.

## Timing assumptions

- The [PostgreSQL schedule test](../../tests/Runwick.Postgres.Tests/ScheduleCaseTests.cs) assumed a new minute could never start between catch-up and inspection. Delaying through a minute boundary produced two legitimate scheduled jobs for one registration. The fixture now targets the final ten minutes of the previous UTC hour and checks the exact first due time. The same boundary delay passed. The full PostgreSQL project passed 574 tests with two opt-in skips.
- The [job statistics test](../../tests/Runwick.Contract.Tests/JobStatsContractTests.cs) assumed the last of 96 buckets always contained a job. With a 95 ms range, the last bucket begins at the exclusive end and the last job belongs in bucket 94, counting from zero. The test keeps the complete six-job comparison and checks both 95 and 96 ms windows explicitly. Reproductions at 60, 95, 96 and 97 ms passed. The statistics class passed 16 tests across SQLite, PostgreSQL and Redis.
- The [queue share test](../../tests/Runwick.Postgres.Tests/CapacityShareTests.cs) on PostgreSQL 16 observed a returning job but its timing query returned SQL NULL. In a separate database a barrier held the first reservation across the test’s clock sample. The queue resumed at 22:49:26.352 UTC and the job was reserved at 22:49:26.376. The later clock sample excluded the reservation once it committed. The fixture now counts existing admissions while the queue is still paused and uses the recorded resume decision as the lower bound. Reservations in the same millisecond count. The delayed-commit case and ten consecutive PostgreSQL 16 checks passed with the original latency and share limits.

## Linux checks on frozen builds

The [test ledger](evidence/checkpoint-screen-2026-12-26/solution-rechecks.json) records results per project, skipped and failed tests, file hashes, the workflow selection checks and which release assemblies matched the workload. It retains failures from earlier runs. The suites ran with 100 sweep seeds on .NET 10, Redis 8.2 with AOF always, PostgreSQL 18 and local SQLite. The table keeps each configuration separate.

| Run | Passed | Failed | Skipped | Status |
| --- | ---: | ---: | ---: | --- |
| First Debug | 2,928 | 1 | 9 | Scheduler boundary |
| First Release | 2,926 | 3 | 9 | Redis authority renewal, SQLite statistics boundary, changed dashboard build |
| Second Debug | 2,928 | 1 | 9 | Changed dashboard build |
| Frozen Inertia.Net 1.15.3, Debug | 2,939 | 0 | 9 | All 18 selection checks passed |
| Frozen Inertia.Net 1.15.3, Release | 2,939 | 0 | 9 | All 18 selection checks passed |
| After queue share fixture fix, Debug | 2,939 | 0 | 9 | All 18 selection checks passed |
| After queue share fixture fix, Release | 2,939 | 0 | 9 | All 18 selection checks passed |
| Closed-run and screen-reader fixes, Debug | 2,946 | 0 | 9 | All 18 selection checks passed |
| Closed-run and screen-reader fixes, Release | 2,946 | 0 | 9 | All 18 selection checks passed |

The dashboard source check failed twice when the client and embedded build changed during testing. The later runs used a fixed client build throughout. The nine skipped cases require explicit opt-in. Three measure workflow telemetry, three perform million-run lookups, two measure outbox throughput and one stresses the PostgreSQL protocol.

The first PostgreSQL 16 rerun on the 1.15.3 build passed 573 and failed the returning-queue test described above. Only the PostgreSQL test assembly changed to fix that fixture. After the fix, PostgreSQL 16 and 17 each passed 574 Release provider tests with two skips and 300 Debug workflow tests with two skips. The first launch found no local PostgreSQL 16 image. The restored images matched both previous digests before any test ran. Both versions reused the binaries from the full runs. All eleven Runwick workload assemblies shared with the Release test outputs matched.

## A stop on a branch the workflow skips

An order can finish without ever running the step named by a stop request. In that case the dashboard showed a completed run with no Resume action. The control API could still record a Resume and advance the revision. A separate Pause request incorrectly reported that the completed run was paused.

The same failures reproduced on SQLite, PostgreSQL, Redis and the memory harness. The stores and management now use [one rule](../../src/Runwick/Workflows/IWorkflowStore.cs) for deciding whether the run can resume. An unused request expires at closure. A separate pause keeps its original behavior. The [store tests](../../tests/Runwick.Harness/Workflows/WorkflowControlTests.cs) check the refusals, revision and history. All 32 focused cases passed. The last two rows above include both this change and the [dashboard speech fix](dashboard-run-page-2026-12-26.md). The seven additional cases cover Pause and Resume on each store and the equivalent behavior in the memory harness.

On that combined build, PostgreSQL 16 and 17 each passed 576 Release provider tests with two skips and 302 Debug workflow tests with two skips. The full builds finished without warnings. All eleven shared assemblies matched the [new Release workload](evidence/checkpoint-screen-2026-12-26/closed153-runtime.sha256). Nine of its twelve Runwick assemblies changed since the preceding workload capture. Recovery or performance measurements on an earlier build do not qualify this one.

## Inertia.Net 1.15.4 and the Redis prototype

The next Linux run passed 2,948 tests in Debug with nine skips. Release passed 2,947 with one failure and nine skips. Both configurations passed all 18 selection checks. PostgreSQL 16 and 17 each passed 576 provider checks in Release and 302 workflow checks in Debug. Each of those four selections skipped two tests.

The failure was in the test-only Redis prototype. A concurrent command encountered another unfinished write after it had already helped five others. The prototype returned its documented recovery response. The test treated that response as fatal. A repeat with the original assemblies passed all 19 prototype tests. The original failure stays in the [ledger](evidence/checkpoint-screen-2026-12-26/solution-rechecks.json).

The [regression test](../../tests/Runwick.Redis.Prototype.Tests/Redis06ParityTests.cs) introduces a sixth interrupted write on purpose. The test client retries the same command with its original deadline. An expired deadline or a store error still ends the attempt. All six appends and one scheduled job must publish exactly once, with matching receipts, audit and outbox totals. The [isolated results](evidence/checkpoint-screen-2026-12-26/redis06-results.json) cover both configurations and the failure cases. The shipping Redis implementation is unchanged by this test fix.

## Generated JSON contracts in management hosts

After integration with the Native AOT work, 136 of 153 dashboard tests failed on the first Release build. The test hosts had reflection-based JSON disabled and lacked generated contract metadata. Enabling generation in the integration projects reduced the failures to 12 in the dashboard and 24 in the HTTP suite. Signal delivery and operator-supplied step results still needed to bind a recorded type name.

The [workflow codec](../../src/Runwick/Workflows/WorkflowDefinition.cs) now looks up explicitly declared JSON roots in the active host's profile when reflection-based JSON is disabled. A missing, ambiguous or differently cased name cannot select a type. The [profile checks](../../tests/Runwick.Dashboard.Tests/WorkflowPayloadTests.cs) cover multiple contexts, custom payloads and isolation between hosts. A separate Native AOT smoke program also checked a custom payload and unknown names.

In the [project reruns](evidence/checkpoint-screen-2026-12-26/management-integration.json), Debug and Release each passed 154 dashboard, 95 HTTP and 20 prototype tests. Eleven Runwick assemblies in the Release test outputs matched the [workload](evidence/checkpoint-screen-2026-12-26/compatible-runtime.sha256). After tightening pause validation, the three affected Release projects passed 154 dashboard, 95 HTTP and 63 CLI tests. The first isolated CLI fixture lacked its two schema files. Both the failing test and the correction were repeated with the schemas present. These project runs cover a later source snapshot than the full solution runs above.

## Full Linux runs after management integration

The [next fixed snapshot](evidence/checkpoint-screen-2026-12-26/integrated-solution.json) included the generated JSON contracts, stricter pause validation and Redis prototype correction. Each configuration ran all ten test projects and used 100 race seeds. Both builds finished with zero warnings and errors.

| Configuration | Passed | Failed | Opt-in skips | Selection checks passed |
| --- | ---: | ---: | ---: | ---: |
| Release | 2,959 | 1 | 9 | 18 of 18 |
| Debug | 2,960 | 0 | 9 | 18 of 18 |

The failure was in the PostgreSQL 18 cancellation test below. The nine skipped cases were the same explicit opt-ins described above. These results precede the [dashboard lookup and history corrections](dashboard-run-page-2026-12-26.md#finding-a-workflow-and-keeping-its-details-current). The project reruns are reported separately.

The same binaries passed 576 Release provider tests and 303 selected Debug workflow tests on each of PostgreSQL 16 and 17. Each of the four runs skipped two cases. All 14 selection checks across the four runs passed. The [Release workload](evidence/checkpoint-screen-2026-12-26/integrated-runtime.sha256) shares the Runwick provider assemblies from that build.

## PostgreSQL lock checks during cancellation and renewal

A cancellation test holds a reservation batch until a cancellation waits on one of its rows. The [original test](../../tests/Runwick.Postgres.Tests/ReserveAndBeginTests.cs) counted every waiting row or transaction lock on the server. An unrelated database could add a waiter, so the count would never reach exactly one. The test could then hold its own lock until cancellation ran out of retries.

The [reproduction](evidence/checkpoint-screen-2026-12-26/postgres-fixture-observations.json) held two writers in a separate database. The old check reproduced all four lock timeouts and the same failure. A replay alongside a 10,000-step workflow also showed unrelated waiters. The first suite did not trace waiters, so the exact blocker in that run is unknown.

The [shared test helper](../../tests/Runwick.Postgres.Tests/CapacityFaultTests.cs) now joins each waiting process to its own database before counting. A transaction ID lock alone does not identify a database. Both the reservation and grouped-finish tests use this helper. The production lock and retry budgets are unchanged.

All 80 controlled executions passed with the correction on PostgreSQL 16, 17 and 18. The [unfiltered PostgreSQL 18 reruns](evidence/checkpoint-screen-2026-12-26/postgres-fixture-rechecks.json) passed 576 tests with two skips in each configuration. Only the PostgreSQL test assembly and its symbols changed in either 235-file deployment. Three repeats of the original cancellation case in isolation also passed.

## Frozen build after the lock and dashboard corrections

On 29 December the [Linux solution checks](evidence/checkpoint-screen-2026-12-26/review-solution.json) passed on the build that includes the database-scoped lock assertions, queue-aware step navigation and the final-step warning. Both configurations used 100 race seeds. Each ran all ten projects, including ordinary jobs.

| Configuration | Passed | Failed | Opt-in skips | Selection checks passed |
| --- | ---: | ---: | ---: | ---: |
| Release | 2,966 | 0 | 9 | 18 of 18 |
| Debug | 2,966 | 0 | 9 | 18 of 18 |

PostgreSQL 16 and 17 each passed 578 Release provider checks and 305 selected Debug workflow checks on those assemblies. Each run skipped two opt-in tests. All 14 additional selection checks passed. The [runtime manifest](evidence/checkpoint-screen-2026-12-26/review-runtime.sha256) identifies the Release workload. The [private packages](packed-recovery-2026-12-27.md#after-the-final-step-and-navigation-fixes) used the same Release assemblies. This covers Linux. SQLite on macOS and Windows remains unverified on this build.
