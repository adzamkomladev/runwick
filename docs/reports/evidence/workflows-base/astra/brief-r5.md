# Round 5 check brief: Runwick Workflows (04325205 -> 02f022a5)

Your round 4 reports (r4-engine.md and r4-stores.md, in this folder) each named a few handoff blockers. Round 5 fixed only those. See `git diff 04325205 02f022a5` and the Changes lines in docs/spec/24-workflows.md named "Astra round 4 blockers".

1. For each blocker you named, say whether it is now fixed.
2. Look for new defects that round 5 brought in: handovers counted as unfinished replay work until handed to the handler; the drain checking in-flight work before the queue; the undo-marker refusal for an uncalled owned retry; digest-less retries owned by every phase; the signal type check that refuses unknown types and retries outside the transaction.
3. Verdict: can this base go to the post-base phase (P0–P3), with your round 3 and round 4 "known gaps" listed for Sol's adversarial pass and the 24-hour soak? Say yes or no. Say no only for a defect that can lose or duplicate a committed effect, leave a run stuck, break an access rule, or corrupt stored history.

Give each item a severity, file:line, a concrete sequence of events, the smallest fix and how sure you are. Write in plain English. Do not edit files.
