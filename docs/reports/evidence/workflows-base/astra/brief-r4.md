# Round 4 check brief: Runwick Workflows (7b85e410 -> 04325205)

Your round 3 reports (r3-engine.md, r3-sql.md, r3-redis.md and r3-mgmt.md, in this folder) each named a few handoff blockers. Round 4 fixed only those. See `git diff 7b85e410 04325205` and the Changes lines in docs/spec/24-workflows.md named "Astra round 3 blockers, …".

1. For each blocker you named, say whether it is now fixed.
2. Look for new defects that round 4 brought in: QuiesceAsync replacing the barrier drain; the owner digest on retry waits; bound signals accepted only while the run is waiting; the in-transaction `accepts` type check; the single lock-then-lease ownership check on PostgreSQL and SQLite; fixed sweep ends on Redis.
3. Verdict: can this base go to the post-base phase (P0–P3), with your round 3 "known gaps" listed for Sol's adversarial pass and the 24-hour soak? Say yes or no. Say no only for a defect that can lose or duplicate a committed effect, leave a run stuck, break an access rule, or corrupt stored history.

Give each item a severity, file:line, a concrete sequence of events, the smallest fix and how sure you are. Write in plain English. Do not edit files.
