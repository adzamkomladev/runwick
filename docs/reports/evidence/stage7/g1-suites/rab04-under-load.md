RAB-04 (Cancellation_inside_a_batch_reaches_only_its_own_job, Postgres.Tests, Release, RUNWICK_TEST_PG empty = Docker-managed PG), 15 iterations each, full Contract suite running in the background the whole time.

BRANCH (stage7-main-b242e9, a86e0b7d): 15/15 passed, 0 failed. Each iteration 7-11 s.
  Load: Contract suite (one run, covered all 15 iterations). Uptime start: load average 4.10, 2.94, 3.88; end: 6.54, 5.31, 4.71.
MAIN (9d69640, built Release for the Contract and Postgres test projects only; Dashboard restore fails with NU1403 hash mismatch for Inertia.Net, unrelated): 15/15 passed, 0 failed. Each iteration 8-16 s.
  Load: Contract suite (one run, covered all 15 iterations). Uptime start: load average 5.36, 5.12, 4.65; end: 7.31, 7.03, 5.61.

Failure messages: none in either checkout.
Verdict: not reproduced under moderate load (loadavg 4-7) on either side; no evidence of a regression from layout 2, but the original failure (lock timeout 55P03 in LockJobAsync during conformance's heavier parallel load) is not ruled out as a rare flake; the conformance run was heavier (several suites at once).
Logs: .../scratchpad/g1-rab04/{branch,main}-loop.log, {branch,main}-iter-N.log, {branch,main}-load-*.log.
Cleanup: killed my own Contract load PIDs (orphaned vstest/testhost processes after each loop); no containers started by me (testcontainers containers belong to the test runs).
