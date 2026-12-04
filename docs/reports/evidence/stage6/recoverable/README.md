# Recoverable throughput matrix (Stage 6, step 4)

Per store and profile: a zero-fault run, then a fault run (two worker kills while handlers have returned and finish is not confirmed, 5% of producer replies
dropped and resent with the same operation ID). Offers run at 100 jobs/s; the `--seconds 600` in the driver is a cap. The fault run's three segments offered
for about 240 s, not 600 (the third segment keeps its 200 s share). Reading notes: the time to clear the backlog after a kill is a lower bound when some held
jobs have no recorded finish (`jobsNeverFinished` in each result); the totals can differ by a few offers because the kill snapshot is taken while offers continue.
Every kill here was a real unsettled-handler kill (`unsettledAtKill` 4 to 13).

## Check changes after review (2026-12-04)

`recoverable.py` gained two checks: `eachKillHeldJobs` (held jobs come from the store reconciliation, not the snapshot taken at the trigger, which can be about 0.1 s older than the kill) and `noResendFailedOrVanished` (no dispatch failed; a segment that ended normally has no dropped reply without a resend; a killed one may lose at most 4 in flight). The saved results were re-checked against both offline and all six store/profile runs pass (held 9 to 50, at most 1 in-flight resend lost). The runs themselves were not repeated: the harness behaviour did not change, only the pass criteria.
