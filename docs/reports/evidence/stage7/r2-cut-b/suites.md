# r2 cut B suites (HEAD 45aea1c5, Release, Redis 8.2 AOF-always on 127.0.0.1:56379, container r2b-redis, removed)

| Project | Passed | Failed | Skipped | Total | Duration |
|---|---|---|---|---|---|
| Runwick.Redis.Tests | 164 | 0 | 0 | 164 | 16m28s |
| Runwick.Contract.Tests (RUNWICK_TEST_STORES=Redis) | 182 | 4 | 5 | 191 | 6m13s |
| Runwick.Core.Tests | 488 | 0 | 0 | 488 | 4m30s |

Redis: 158 baseline + 6 new tests (RedisArgsIdentityTests).

Contract: the 4 failures are the expected "No data found" theories (same as base 982a203):
- No data found for Runwick.Contract.Tests.ManagementContractTests.A_read_the_caller_cancels_is_a_cancellation_not_an_unavailable_store
- No data found for Runwick.Contract.Tests.ScheduleContractTests.A_lost_materialization_reply_keeps_the_same_command
- No data found for Runwick.Contract.Tests.TelemetryContractTests.Staging_is_a_stage_span
- No data found for Runwick.Contract.Tests.UpgradeContractTests.A_new_store_identity_refuses_everything_bound_to_the_old_one

trx: trx/redis.trx, trx/contract.trx, trx/core.trx; logs redis.log, contract.log, core.log.
