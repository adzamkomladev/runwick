Row 9 suites at bbecdb5 (Release build clean, 0 warnings). Postgres on postgres:18, own redis:8.2 AOF-always container (removed).

| Suite | Passed | Failed | Skipped | Duration |
|---|---|---|---|---|
| Postgres | 366 | 0 | 0 | 11m02s |
| Contract (all stores) | 534 -> 535 after rerun | 1 (flaky, passed alone) | 0 | 11m06s |
| Outbox | 79 | 0 | 2 | 2m17s |
| Dashboard | 57 | 0 | 0 | 18s |
| Cli | 21 | 0 | 0 | 24s |
| Workloads | no test project (bench harness, not run) | | | |

Fault-point / proxy / lost-reply tests (CMD-01, CMD-03w, PGX-05, RateGateRace, kill-after-phase): all live in the Postgres suite (CommandIdentityTests, ConstraintFaultTests, RateGateRaceTests, ControlProtocolTests, etc.), which finished 366/366 with 0 failed and 0 skipped, so every rewritten one ran and passed. I did not list them per name from the log (default verbosity prints only failures).

Only failure: Contract FinishAndClaimContractTests.A_refused_call_stops_the_option_and_separate_calls_finish_everything(kind: Redis), FC-11.
First error: Assert.Equal() Failure, Expected 1, Actual 2 at FinishAndClaimContractTests.cs:83 (w.Engine.Completion.CombinedCalls). Rerun alone (both kinds): 2/2 passed. Redis FinishAndClaim combined-call counter, not touched by row 9 (Postgres dispatch); looks like a race (second combined call before the refusal disables the option) under full-suite load. Not a row 9 regression as far as I can tell.

No known-flaky tests (OUTBOX-09, ScheduleCase, PlanGuard) failed.
