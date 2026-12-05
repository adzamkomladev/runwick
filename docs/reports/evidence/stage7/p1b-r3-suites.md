# Phase 1B row 3 (48f3447) test run

Build Release: OK, 0 warnings, 0 errors. Workloads is not a test project (skipped).

| Suite | Passed | Failed | Skipped | Duration |
|---|---|---|---|---|
| Postgres (postgres:18) | 365 | 1 | 0 | 10m48s |
| Contract (all stores, Redis 8.2) | 535 | 0 | 0 | 11m41s |
| Outbox | 78 | 1 | 2 | 2m12s |
| Dashboard | 57 | 0 | 0 | 20s |
| Cli | 21 | 0 | 0 | 26s |

## Real failure (1)
Runwick.Postgres.Tests.PayloadProfileAgreementTests.Payload_profile_must_match_its_job_without_the_composite_key
- Reproduces alone (failed twice).
- First error: Assert.Null() Failure; actual Npgsql.PostgresException 23502: null value in column "generation_created_at" of relation "jobs" violates not-null constraint.
- Points at the test's raw SQL, not a product function. InsertJob() (PayloadProfileAgreementTests.cs line 18-22) does a raw INSERT INTO runwick.jobs without the new NOT NULL column generation_created_at. Called via TryAsync (line 37) from the test body (line 78 first matching-profile insert; stack also shows 120/124).
- Fix: add generation_created_at (probably = now()) to InsertJob's column list, or check whether the column should have a DEFAULT. No SQL function failed here.

## Flaky, passed on rerun alone
Runwick.Outbox.Tests.GroupedDeliveryTests.A_stalled_relay_whose_group_answers_after_a_takeover_cannot_confirm_with_its_stale_tokens(kind: Postgres): "Message ... stayed leased; expected delivered" (OutboxSupport.cs:264, GroupedDeliveryTests.cs:361). Passed 2/2 alone. Not in the known-flaky list, but it passed alone, so likely timing. Worth watching since it is Postgres leasing.

No other failures. Redis container p1b-r3-redis removed; bench-pg and bench-redis untouched. Logs in this folder: pg.log, Contract.log, Outbox.log, Dashboard.log, Cli.log.
