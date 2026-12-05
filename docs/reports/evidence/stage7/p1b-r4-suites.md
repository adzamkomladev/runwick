Phase 1B row 4 @ 7312d5d, Release build 0 warn/0 err. Workloads is not a test project.
Suite | passed | failed | skipped | duration
Postgres pg18 | 366 | 0 | 0 | 11m11s
Postgres pg16 | 366 | 0 | 0 | 11m20s
Contract (all stores) | 534 | 1* | 0 | 12m36s
Outbox | 78 | 1* | 2 | 2m09s
Dashboard | 57 | 0 | 0 | 20s
Cli | 21 | 0 | 0 | 48s
*Both passed on solo rerun (flaky/timing):
- Contract FinishAndClaimContractTests.A_refused_call_stops_the_option_and_separate_calls_finish_everything(Postgres) (FC-11): Assert.Equal Expected 1, Actual 2 at FinishAndClaimContractTests.cs:83 (CombinedCalls; two combined calls started before the refusal turned the option off, concurrency race with 4 workers). Rerun: pass.
- Outbox GroupedDeliveryTests.A_stalled_relay_whose_group_answers_after_a_takeover_cannot_confirm_with_its_stale_tokens(Postgres): "stayed leased; expected delivered" at OutboxSupport.WaitStateAsync:264 (GroupedDeliveryTests.cs:361). Not on the known-flaky list (OUTBOX-09 is), but passed alone. Rerun: pass.
Fault-point/proxy/lost-reply (CMD-01, CMD-03w, PGX-05, RateGateRace, kill-after-phase), lease renew/expiry, stale-lease finish, permits, mgmt job detail, stats by worker, QueueOfAsync/error disclosure: all passed on pg18 and pg16.
Redis container removed.
