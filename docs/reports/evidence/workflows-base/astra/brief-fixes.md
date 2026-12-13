# Re-check brief: the fixes for your earlier Workflows review (2e9ba984 -> 570a00a6)

Earlier you reviewed Runwick Workflows. Your reports are in this folder: engine.md, postgres.md, sqlite.md, redis.md, mgmt.md and edges.md. Three coders then fixed the findings. The checkout is now at 570a00a6; see `git diff 2e9ba984 570a00a6` and the "2026-12-12 (Astra review fixes, …)" Changes lines in docs/spec/24-workflows.md.

1. For each earlier finding in your area, say whether the fix is correct and complete, partial, or missing. The coders rejected none. These were deferred or partly fixed on purpose: engine 7 (wait metrics); edges 7 (edges recorded after a crash); Redis 14 and 17; unbounded step loads at claim; and binding a management signal to the exact wait. Check those claims too.
2. Look for new defects that the fixes brought in, the same kinds as before: correctness, lost or duplicated effects, races, crash windows, fencing, permission or secret leaks, unbounded work. Also check the merge of the engine and store fixes in WorkflowActivationHandler.Fault and in WorkflowContext (StoreOutcomeUnknownException).

Give each item a severity, file:line, a concrete sequence of events, the smallest fix and how sure you are. Write in plain English. Do not edit files.
