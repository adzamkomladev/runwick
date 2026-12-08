# PostgreSQL protocol desync fix (2026-12-08)

Fix: `MaxAutoPrepare = 0` on Runwick-owned control and work pools (npgsql/npgsql#6391, open; Npgsql 10.0.3).
Linux host, busy (load 9-20, other projects running).

Focused PreparedStatementTests + ProtocolDesyncStressTests (stress test skipped without the opt-in):
```
 14:52:05 up  1:39,  7 users,  load average: 9.03, 17.75, 35.52
Passed!  - Failed:     0, Passed:     6, Skipped:     1, Total:     7, Duration: 22 s - Runwick.Postgres.Tests.dll (net10.0)
```

Opt-in stress, RUNWICK_DESYNC_SECONDS=60 (failed with the DataRow error before the fix, see pg-protocol-stress-first.md):
```
Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2, Duration: 1 m 11 s - Runwick.Postgres.Tests.dll (net10.0)
 14:54:03 up  1:41,  7 users,  load average: 20.31, 19.43, 34.01
```
Includes the new regression test A_failed_insert_does_not_corrupt_the_next_result_on_the_same_connection.
Cost of turning off automatic preparation: paired PostgreSQL CI bench still owed.
