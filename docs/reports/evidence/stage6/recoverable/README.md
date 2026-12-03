# Recoverable throughput matrix (Stage 6, step 4)

Per store and profile: a zero-fault run, then a fault run (two worker kills while handlers have returned and finish is not confirmed, 5% of producer replies
dropped and resent with the same operation ID). Offers run at 100 jobs/s; the `--seconds 600` in the driver is a cap. The fault run's three segments offered
for about 240 s, not 600 (the third segment keeps its 200 s share). Reading notes: the time to clear the backlog after a kill is a lower bound when some held
jobs have no recorded finish (`jobsNeverFinished` in each result); the totals can differ by a few offers because the kill snapshot is taken while offers continue.
Every kill here was a real unsettled-handler kill (`unsettledAtKill` 4 to 13).
