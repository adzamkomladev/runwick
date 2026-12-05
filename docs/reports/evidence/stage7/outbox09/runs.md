# OUTBOX-09 runs (2026-12-05)

## Branch before fix (ca4b20c), 10 runs
Stage 7 rerun: A_stalled_relay_whose_group_answers_after_a_takeover_cannot_confirm_with_its_stale_tokens, 10 runs (Release, --no-build).
Whole test: 3 passed, 7 failed.
Per kind: Postgres 7 fail / 3 pass. The other case passed 10 of 10 (its kind is not named in the log).
Failure first lines (Postgres):
- "Message 01a247b0-... stayed leased; expected delivered." (runs 2, 10)
- "timed out waiting for relay 1's stale marks to be refused" (runs 3, 5, 7, 8, 9)
Host 1-min load: 1.14 before, 0.58 after.

## main 9d69640, 7 runs
run1: Failed. Kind: Sqlite. First Error Message: timed out waiting for relay 1's stale marks to be refused
run2: Passed (2 of 2)
run3: Failed. Kind: Postgres. First Error Message: Message 01a247c3-5514-7200-9ecb-46dccd90672c stayed leased; expected delivered.
run4: Failed. Kind: Sqlite. First Error Message: timed out waiting for relay 1's stale marks to be refused
run5: Failed. Kind: Postgres. First Error Message: timed out waiting for relay 1's stale marks to be refused
run6: Passed (2 of 2)
run7: Passed (2 of 2)
Postgres failed 2 of 7

## After fix, 10 runs + Outbox suite
Build: 0 errors. OUTBOX-09: 10/10 runs passed (each run = 2 tests, Postgres+Sqlite, 20/20 passes), no failures. Suite: 79 passed, 0 failed, 2 skipped (SqliteBatchedMarkTests bench). Load 2.72-7.30. No Redis needed.
