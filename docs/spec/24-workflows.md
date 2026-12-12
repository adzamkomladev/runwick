# 24 — Durable workflows

**Sources:** docs/plans/durable-workflows-plan.md (decisions 1–13, 7 and 11 December 2026), docs/plans/durable-workflows-test-plan.md, docs/proposals/durable-workflows.md, docs/proposals/durable-workflows-syntax.md, docs/reports/prior-art-durable-workflows.md, docs/reports/prior-art-wolverine-workflows.md.

## Changes

- 2026-12-12 (Astra re-check fixes, management): a fork or edit-and-rerun on a host without an activation queue is refused (400 `workflow_not_registered`) and not offered. A fork preview is planned by the store as the fork command plans it: every wait of the run counts as met again (fresh input and children from waits before the cut too), with the fork's blockers and no separate filtering in the session. Child IDs a reader may not see are left out of analysis (a child interval is named by its wait ID; a child job's ID only for `Jobs.Read` on every queue), of history (`newRunId`) and of audit rows (the `newRunId` detail). A preview checks child runs in one read, child jobs only once each and at most 100 for a queue-scoped `Jobs.Read`. A bulk retry preview reads each run once and skips stale items. The dashboard's bulk preview holds its 100-item cap. A management signal may name the wait it is for (`waitId`): it is then refused as 409 `stale_wait` unless that wait is still open at the same event name and correlation (a resend of a stored message is still answered by the store); the dashboard signal always sends it. The compensate preview offers what the store accepts (succeeded or pending registered steps, not inherited, not yet undone in this generation, in the store's quiescent states) and the action stays offered after a finished compensation. A fork's inherited steps read as `inherited`. The dashboard keeps an unanswered start's command ID across dialog openings, and "Load more" replaces the steps when the cursor was refused. Details in §13.5, §17.1, §17.2, §17.4, §18.2, §18.5, §18.6 and §19.6.
- 2026-12-12 (Astra review fixes, management and dashboard): grants hold per queue everywhere. Workflow audit rows (list and stats) count only for runs in the caller's `Workflows.Read` queues, filtered in the store before the limit, with the audit cursor sealed to that queue set; the attribute lookup filters by queue before its limit. Bulk needs `Workflows.Bulk` on each item's queue; fork and edit-and-rerun need `Workflows.Start` on the queue the new run lands on (this host's activation queue), not the source's. Rerun and fork previews name only the child jobs and runs the caller may read, and a fork preview leaves out the in-place blockers. The start-intent job (`runwick.workflow.start`) is refused by the generic job controls, payload reveal and dispatch like the activation job, and an attempt error reveal of either job is refused too. The steps cursor is bound to the run's generation. Analysis tries at most 50 child IDs, reading only visible ones with detail kept. Workflow bulk takes up to 200 items as §17.3 said (the dashboard and CLI keep 100); a bulk retry preview names the run's only failed step or reports `step_required`. Dashboard: start needs `Workflows.Read` before the run is made; workflow audit reasons never reach a prop; a signal answered `run_closed` or `retired` is reported as not applied; an action dialog keeps the revision it opened at and asks again when a poll moves the run; compensation always sends the chosen steps (1 to 100); an unchanged start keeps its command ID; "Load more" drops its pages when the generation changes. Details in §17.1, §17.2, §18.1, §18.2, §18.5, §18.6 and §18.10.
- 2026-12-12 (Astra re-check fixes, engine): an ambiguous caller-transaction commit counts as committed only when this try's `succeeded` checkpoint exists; a `pending` row proves nothing (§15.3). An unresolved commit or lost ownership wins over an ordinary fault reported first by a parallel step, so the run is never settled over it (§4). A delivered result counts for the skipped-history check only after the handler code it resumed has run; a park that creates a child is checked like a new step; at return every unreplayed wait is checked, including one whose dependency list was cut; an open parked retry stands for its step (§2.4). A pending step is not run again when an operator compensated it or it was left by an earlier generation: `workflow_effect_unresolved` (§2.5). No pending row is written for a body that never started because the run was abandoned (§8). An undo's own steps finish before its target's marker is saved (§13.5). A group's digest binds each member's address to its payload type; inputs digest over their canonical JSON, under their limits, for starts and children; a child or successor whose newest version returns another result type is refused (§2.4, §3, §9). The invocation's outcome is read after every item the handler queued has run (§19.8). The test helper's store retires open waits on abandonment, latches a due deadline at park, and treats message IDs as duplicates across a continuation chain (§20).
- 2026-12-12 (Astra review fixes, engine): replay checks no longer use the call position: a step or wait whose saved digest differs is a mismatch, and so is saved history the code skips — a new effect is not admitted while a saved operation whose recorded dependencies were all replayed was never called again, and a handler cannot return or continue with saved steps it did not call (§2.4, §5). Event, read, sleep, group and child waits store a semantic digest (§2.4, `digest` on `wf_waits` in PostgreSQL revision 34 and SQLite revision 5, a field of the Redis wait record, edited in place). A parked retry's due time is saved with its tries; a compensatable step is saved `pending` before its body (§2.5). Attempt rows keep only a failed try's code (§2.5). A permanent failure thrown by the handler fails the run at once; a handler that returns after a wait suspended it parks (§4). No queued step body starts once the run is abandoned; an activation that finds the deadline already passed runs the cleanup; a cleanup cannot continue as new (§8). Children and successors run the newest version of the workflow name (§9). Each compensation target's undo steps and waits have identities of their own (§13.5). The start conflict compares version, queue and timeout as well as the input (§3). At most the 16 most recent dependencies are recorded per call, and results reach handler code in delivery order (§19.8). The test helper moves time through a running activation's deadline, applies fakes and wait names to cleanups, and does not retry a child job that throws a permanent failure before returning (§20.2).
- 2026-12-12 (Astra review fixes, stores): store safety on PostgreSQL, SQLite and Redis. The claim and every fenced write also check the activation job itself: running, this attempt current, lease unexpired at the store clock (§2.3); a stale attempt claims nothing and its writes are `workflow_ownership_lost`. A claim latches a due deadline before the snapshot, and a park does too (§8). Abandonment retires the run's open waits (§8). A wait's timer job is recorded (`wf_waits.timer_job`, Redis `TimerJob`) and the recovery pass restages a lost timer; it repairs a compensating run whose activation is gone, rechecks a child job's outcome in the delivering transaction, and reads bounded indexed pages (new partial indexes on `wf_runs`) (§11). Message IDs are duplicates across a continuation chain (§9). A fork copies no waits and marks inherited steps; compensating an inherited step is `workflow_step_inherited` (§13.5). Job history keeps a job with an undelivered child link; workflow expiry shares the batch's row and byte budget; `WaitForResultAsync` on an expired result throws `detail_expired` (§17.6). Every workflow transaction checks the store and application gates (maintenance refuses it; on Redis a transition that creates jobs uses the creation gate). A caller-transaction checkpoint that already exists refuses the transaction, the ambiguous-commit read runs behind the run lock, and an unresolved outcome ends the activation instead of running the body again (§15.3). Redis: workflow reads feed the history check (22 §2.4), a staged Finish past its deadline is refused, a reused child job is linked under its real ID, and the index entries survive any error code. SQLite: workflow writes take the lane permit and retry a busy write lock; the 0005 audit rebuild keeps the audit ID sequence. Revisions edited in place (unreleased).
- 2026-12-12 (recorded dependencies): new §19.8. Steps, waits and children record the operations whose results the handler had when it called them (`depends_on` on PostgreSQL revision 34, SQLite revision 5, Redis layout 4, edited in place); the handler runs on its own synchronization context so the edges are the same live and on replay. The steps read adds an optional `dependsOn`; the critical path follows the edges and flags runs without them (`dependencies_not_recorded`, §19.6); the dashboard graph is drawn from them (§18.10).
- 2026-12-12 (test helper): new §20 — `WorkflowHarness` in `Runwick.Testing` runs workflows with the production engine on a simulated in-memory store with a manual clock: fakes for steps, a crash after a named step, waiting for a named wait, events, time travel, results, the ordered step list and the operator controls. Most of the shared workflow cases also run in memory (`WorkflowHarnessTests`); §20.3 lists those that cannot and why.
- 2026-12-12 (B6 gaps): the dashboard items that needed store data, on all three stores. Run summaries carry `dueAt` (the earliest open due time of a waiting run) and the list takes `overdue` (waiting more than the gauges' one-minute grace past due, filtered in the store); stats carry `overdue` from the gauges' indexed sample and, when asked for a bucket, a `series` of runs created per bucket by current state (`CountBucketsAsync`, created-order index). Open `any`/`all` waits carry `members` and `received`. Waits store the declared payload type (`wf_waits.event_type`, Redis wait doc `EventType`; revisions edited in place, unreleased), and a management signal whose payload does not bind to an open wait's type is 400 `workflow_signal_type_mismatch`. The job read of an activation carries `workflowRunId` (decoded in the store, shown only with `Workflows.Read` on its queue); a start-intent schedule's definition carries `workflow`. The job list leaves activations out in the store query (`HideActivations`). Audit stats leave workflow rows out in the store for a caller without `Workflows.Read`. PostgreSQL diagnostics size the workflow tables (`workflowTables`). Compare aligns steps by kind and name (`steps`). Details in §17.2, §17.4 and §18.
- 2026-12-12 (B8, docs): a Workflows section on the docs site (overview, writing, operating, stores, testing, upgrading, limits), a runnable order-fulfilment sample (`samples/Runwick.Samples.Workflows`), a compile check for every C# block on those pages (`samples/Runwick.Docs.Snippets`, `docs/Runwick.Docs/scripts/sync-snippets.mjs`), and the v0.4.0 release notes (unreleased). WF43 ran from locally packed packages on SQLite with no network. No behaviour change.
- 2026-12-12 (B6): the dashboard's Workflows pages (§18): list, definitions, compare, run (steps, waterfall, graph, table, bottlenecks, history, audit) and step, with every operator action as a dialog, a business-ID lookup, start, bulk and an audited reveal; workflow parts on the Overview, Runs, Run, Jobs, Queues, Workers, Store, Retention, Audit and notification pages. Workers now publish the workflow versions they can run (worker detail `workflows`), so the Definitions and Workers pages can warn when no live worker can run a version with live runs. The audit list hides workflow rows from a caller without `Workflows.Read`. The dashboard's POST pipeline redirects to a new run (fork, edit and rerun, start) only when the caller can read it.
- 2026-12-12 (B7, telemetry): new §19 — the workflow instruments, spans and logs (frozen in 18), stored observations (activation timings, wait and attempt times, per-try resource usage), the run analysis rules, and the Redis run indexes that replace the `wf:runs` scan (no 20,000-run limit).
- 2026-12-12 (B5): workflow management on all three stores (§17): sixteen explicit `Workflows.*` permissions, session reads and commands, the HTTP routes of the plan's table under `{prefix}/v1`, `runwick workflows …`, management audit rows for every operator command and reveal, and workflow detail retention (410 once expired). B3 review fixes: supply-result binds the JSON to the step's recorded result type with the run serializer profile (§17.4); bulk returns the outcomes already applied when cancelled part-way (§17.3); rerun clears the replaced generation's compensation fields. In-place schema edits (unreleased revisions): `wf_runs.detail_expired_at`, `wf_steps.result_type`, a list index and an expiry index on each SQL store; the `management_audit` operation and target-kind checks admit the workflow operations and `workflow` (PostgreSQL `management_audit_operation_v8_ck`, `management_audit_target_kind_v6_ck`; SQLite rebuilds the table in `0005_workflows`; Redis has no check). The Redis run document gains `DetailExpiredAt` and each step `ResultType`.
- 2026-12-12 (B4, SQLite): workflows on SQLite (§15). Migration `0005_workflows` (schema revision 5) adds the PostgreSQL tables with the `runwick_wf_` prefix and changes nothing else, so a revision-4 (v0.3.0) store upgrades in place. `ISqliteWorkflowStarter` starts a run inside a caller's `SqliteTransaction`. Caller-transaction steps on PostgreSQL and SQLite (§15.3): `wf.StepInTransactionAsync(name, (tx, step) => …)` commits the step's business writes and its checkpoint in one local transaction, fenced by ownership, with an ambiguous commit resolved by reading the step row. The PostgreSQL workflow test bodies moved to `tests/Runwick.Harness/Workflows` and run on both stores. Store start-up no longer refuses `AddWorkflow` on SQLite.
- 2026-12-12 (B4, Redis): the Redis store runs workflows (§16). Layout revision 4 adds the workflow keys under each application's prefix; a layout 3 store upgrades in place (22 §9.2, 23 Changes 2026-12-12). Same behaviour and codes as PostgreSQL, proven by the Redis runs of the workflow cases; the differences are listed in §16.4.
- 2026-12-12 (B3 part 2, PostgreSQL): operator controls with command receipts and run history (§13): pause and resume, retry a failed step, supply a step result, rerun from a step with a preview, fork from a checkpoint, edit and rerun, compensation through registered undo steps, and bulk. Execution generation and the stable external idempotency key (§13.6). Start paths (§14): a staged start inside a caller's `NpgsqlTransaction`, the start-intent job used by the outbox and by schedules. Run attributes as a start option, counted across activations, and filterable (§14.4). Revision 34 is edited in place: `wf_runs` gains `generation`, `paused_at`, `source_run_id`, `source_kind`, `source_step_id`, `compensation_state`, `compensation_steps`, `compensation_error`, `prior_state`; `wf_steps` gains `generation`; new tables `wf_superseded` and `wf_history`; index `wf_attributes (name, value, run_id)` (PLAN-04 lists it as a filter index, §5).
- 2026-12-12 (B3 review): finishing or continuing a run whose deadline has passed on the store clock latches `timed_out` first, even if the activation's watcher has not noticed yet, so a result that arrives after the deadline cannot complete the run.
- 2026-12-12 (B3 part 1, PostgreSQL): event groups, FIFO reads and correlated waits (§7); cancellation, whole-run deadlines and cleanup (§8); child jobs, child workflows and continuation (§9); the version capability filter and patch markers (§10); the recovery pass (§11). Revision 34 is edited in place (unreleased): `wf_runs` gains deadline, abandonment, cleanup, parent, chain and current-activation columns and three states; `wf_waits` gains six kinds, the state `retired` and correlation, group and child columns; `wf_inbox` gains `correlation_id`; new table `wf_child_jobs`. The activation job's payload version is now the workflow version's capability number. `SignalAsync` takes an optional correlation ID and can answer `Retired`. `ResolveWaitAsync` takes a list; `FinishAsync` and `ContinueAsync` report whether they settled. Deviations from the plan are listed in §12.
- 2026-12-11 (B2 review): the three secondary indexes are dropped from revision 34. Nothing in B2 reads them, and PLAN-04 requires a plan guard for a growing table with two indexes. A store error or lost ownership inside an activation is now an orchestration fault (retried, the last execution fails the run) instead of leaving the run `running`. A handler that returns after a wait suspended the invocation parks instead of completing.
- 2026-12-11 (B0): chapter created. It records the B0 decisions the plan asked for (§2) and the contracts and PostgreSQL storage for the first vertical slice (B1, B2). Later milestones add their sections here and in the chapters they touch. Nothing in this chapter changes the behaviour of ordinary jobs.
- 2026-12-11 (B1/B2 implementation): contracts, engine and PostgreSQL storage landed. Details the B0 text left open, now normative: the claim rules and `owner_job` (§2.3); `wf_steps` gains `ordinal` (call position, used to detect a renamed step) and `error_message`, `wf_waits` gains `created_at` and `resolved_at` (§5); a step body that throws `PermanentJobFailureException` is a `Failed` step with that code; the tries before a parked retry are saved in their own fenced call just before the park (§2.5); a message found at park time continues the activation by calling the handler again from the top (§2.2); client-side shapes of `WorkflowStart`, `SignalReceipt`, `WorkflowStatus` and `WorkflowException` (§3). A revision-33 store is told to run migrate instead of being called layout 1.

## 1. What a workflow is, in one paragraph

A workflow run has one stable run ID and a durable record. Each time the run has work to do, Runwick dispatches an ordinary job of the internal type `runwick.workflow.activation` (an **activation**). The activation job loads the run, calls the user's handler from the top, returns saved results for steps that already finished, runs new steps, and stops when the handler returns or reaches a durable wait. Stopping at a wait **parks** the run: the wait is saved and the activation job finishes in the same store transaction, so the worker slot is free and nothing is held in memory.

Because activations are ordinary jobs, they get queue admission, leases, lease recovery, middleware and the worker's concurrency limits with no new machinery.

## 2. B0 decisions

### 2.1 Suspension (plan "B0 decisions" item 1)

Decision: **suspension never uses an exception.** When the handler reaches a wait that cannot be answered now, the workflow context sets an irreversible **latch** for the current invocation and returns a task that never completes. The runner awaits `Task.WhenAny(handlerTask, latchTask)`.

- A `catch (Exception)` in user code cannot swallow a suspension, because nothing is thrown. A caught suspension cannot publish success, because the handler task never completes.
- `finally` blocks and `using` disposals after the suspended await do not run in that invocation. The attempt's DI scope is still disposed by the job pipeline. This is documented as a rule: workflow code between steps must not hold resources across a wait.
- After the latch is set, every further call on the context (new step, new wait, new child) also returns a never-completing task and starts no effect.
- Step bodies already started before the latch are **drained**: the runner waits for each in-flight body to finish and saves its result before it parks. This is what makes `Task.WhenAll` over parallel steps safe when one sibling waits.
- An await that is already answered (event already in the inbox, sleep already due, step already saved) completes synchronously in the same invocation, without parking.
- Only effects submitted through the workflow context are covered. Runwick cannot stop arbitrary I/O written between steps.

Rejected: exception-based suspension (swallowed by `catch (Exception)`, and different behaviour before and after a crash).

### 2.2 Atomic progress (item 2)

Decision for PostgreSQL and SQLite: **every workflow transition that also ends or creates an activation is one local transaction that uses the store's existing staged paths.**

| Transition | One transaction containing |
|---|---|
| Start | run row + business binding + staged dispatch of the first activation job |
| Park | wait row(s) + run state `waiting` + timer activation job staged with `NotBefore` (if the wait has a deadline) + staged completion of the current activation job |
| Complete / fail / needs attention | run outcome + staged completion of the current activation job |
| Signal | inbox row; if a matching wait is open, the wait is closed, the run goes to `ready` and the next activation job is staged |
| Timer fires | the timer activation checks that its wait ID is still open; if so it resolves the wait as timed out (or as slept) and runs the handler; if not it finishes as a no-op |

The run row is locked (`SELECT … FOR UPDATE` on PostgreSQL, the single writer on SQLite) by park and by signal, so they serialize: a signal either sees the run `running` (message only stored; the parker finds it before parking, consumes it in the park transaction instead of parking, and the same activation calls the handler again from the top, where the wait now replays as answered) or `waiting` (it wakes the run). A notification is never needed for correctness. A signal whose matching wait is due at or before the store's current time only stores the message: at equality the timeout wins.

Timer decision (plan "Two options for B0", option 1): **timers are delayed activation jobs.** No second scanner. An early event wakes the run with a new activation; the delayed job later runs, sees its wait closed and finishes as a no-op. The cost is one stale job per wait with a deadline that ends early; WF22 measures it. The due-wait index stays available as the fallback if a million-parked-run measurement shows the job table suffers.

Redis has no caller transaction. Its park, signal and complete are single Lua scripts (B4).

### 2.3 Ownership fence

Each activation job carries `(runId, activationSeq)`. When it starts, the engine **claims** the run: `UPDATE … SET owner_attempt = @attemptId WHERE run_id = @run AND activation_seq = @seq AND state IN ('ready','running')`. Every later write of that activation (step save, wait resolution, park, complete) includes `owner_attempt = @attemptId` in its condition.

The claim locks the run row and applies these rules in order; anything else is a stale activation that finishes as a no-op:

1. The run is `running` and `owner_job` is this activation's job ID: a later attempt of the same job retakes the run.
2. No wait ID in the payload and the run is `ready`: a start or signal wake.
3. A wait ID in the payload (a timer), the run is `waiting` and that wait is still `open`: the wait is closed (`timed_out` for an event wait, `resolved` for a sleep or retry) in the same transaction.

Before any of these, the claim checks the activation job itself: it is `running`, the claiming attempt is its current attempt and its lease has not expired at the store clock (sampled after the lock). Otherwise the claim is a no-op, so an attempt that stalled past its lease never takes the run back. Every fenced write checks the same three facts for the run's owner job together with `owner_attempt`, so a write after lease expiry is `workflow_ownership_lost` even before another attempt has claimed. A worker without the run's `(name, version)` throws `workflow_version_unsupported` before the claim commits, so the run keeps its state. A later attempt of the same activation job (after lease loss) takes ownership, and every write of the old attempt is rejected (`workflow_ownership_lost`). The activation's own staged completion is still checked by the job lease, so a stale attempt can never finish the job either.

### 2.4 Replay identity and limits (item 3)

- A step's identity is `(kind, name, key, occurrence)`. `occurrence` counts earlier calls with the same `(kind, name, key)` in this invocation, in call order. Keyed fan-out uses `key` and is therefore independent of completion order.
- Each saved step stores a **digest**: SHA-256 over the canonical encoding of kind, name, key, occurrence, result contract type name and, for reusable steps, the serialized input. On replay a different digest stops the run in `needs_attention` with code `workflow_replay_mismatch` before any new effect.
- Each event, read, sleep, group and child wait stores a **semantic digest** (domain `runwick.workflow-wait.v1`, WF27) of its declared intent: the payload type and requested timeout of an event or read wait, each member's address with its own payload type (in address order) and the timeout of a group, the requested delay (or absolute instant) of a sleep, the target type and input of a child. A saved wait whose digest differs is a mismatch before its old outcome is reused.
- **Skipped history is a mismatch.** A new step body is admitted as an item of the handler's context (§19.8) after the handler code that called it; if by then a saved step or wait whose recorded dependencies were all replayed has not been called again, the code no longer makes that call and the run stops with `workflow_replay_mismatch` before the new effect. A handler that returns, or continues as new, with a saved step it never called again is a mismatch too. Saved operations replayed in another order (parallel branches resuming differently, or reordered code) are accepted: nothing is skipped, and replay compresses timing, so the order replayed results reach the code cannot be compared with the order of the original run without refusing unchanged parallel code. A result counts as replayed for this check only once the handler code it resumed has run (that code may be about to call what depended on it). A park that creates a child job or workflow is a new effect and is checked the same way. An open parked retry (§2.5) stands for its step: a renamed or removed step with a saved retry is skipped history. At return every saved wait not called again whose recorded dependencies were all replayed is a mismatch, also one whose dependency list was cut at the limit (§19.8), which is not judged before.
- Limits (spec 06 values, first cut, to be calibrated by WF22): input 256 KiB, step result 256 KiB, signal payload 64 KiB, steps per run 10,000, parallel step bodies per activation 32, attributes per run 16 (name 64 bytes, value 256 bytes). Going over a limit is an error at the call; durable values are never truncated.

### 2.5 Step attempt records (decision 12)

Every try of a step is one immutable attempt row, written in the **same store call** as the step result after the try ends. Nothing is written when a try starts, except for compensatable steps: a step named in `[Compensates]` is saved in state `pending` (its identity and dependencies, no result) before its body first runs, so a cancellation or an operator compensation finds it even when the worker dies before the result is saved; the result replaces that row. A retried step writes one attempt row per try and its result row on the final try. A retry that parks (delay of 1 s or more) has no result yet: its tries and the open retry wait with its due time are saved in one fenced call just before the park, so a fresh activation after a crash still waits for the due time; the next try continues the numbering and keeps the step's first dependencies. A `pending` row is run again after a crash with the same idempotency key; it is not run again, and the run stops in `needs_attention` with `workflow_effect_unresolved`, when an operator compensated it (an `undone` marker for its generation) or when it was left by an earlier generation (a rerun from a later step keeps it and would run it under a new key): the effect may have happened, so an operator settles it by a rerun from that step. An attempt row keeps only a failed try's own code; retry reasons and exception text (which can hold secrets) stay out of attempt rows, and the step's error message, behind the audited reveal, keeps the last one.

## 3. Contracts (B1)

Public types live in `Runwick.Contracts` (namespace `Runwick`):

```csharp
public interface IWorkflow<TResult>;
public interface IWorkflowHandler<in TInput, TResult> where TInput : class, IWorkflow<TResult>
{
    Task<TResult> RunAsync(TInput input, IWorkflowContext wf, CancellationToken cancellationToken);
}

[AttributeUsage(AttributeTargets.Class)] public sealed class WorkflowNameAttribute(string name) : Attribute
{ public string Name { get; } = name; public int Version { get; set; } = 1; }

public interface IWorkflowContext
{
    WorkflowRunId RunId { get; }
    Task<T> StepAsync<T>(string name, Func<Task<T>> body, string? key = null);
    Task StepAsync(string name, Func<Task> body, string? key = null);
    Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<Task<StepResult<T>>> body, string? key = null);
    Task<EventOutcome<T>> WaitForEventAsync<T>(string eventName, TimeSpan? timeout = null);
    Task SleepAsync(string name, TimeSpan delay);
    Task SleepUntilAsync(string name, DateTimeOffset until);
    void SetAttribute(string name, string value);
}

public interface IWorkflowClient
{
    Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, WorkflowStartOptions? options = null, CancellationToken ct = default);
    Task<SignalReceipt> SignalAsync<T>(WorkflowRunId runId, string eventName, T payload, string messageId, CancellationToken ct = default);
    Task<WorkflowStatus?> GetAsync(WorkflowRunId runId, CancellationToken ct = default);
    Task<WorkflowOutcome<TResult>> WaitForResultAsync<TResult>(WorkflowRunId runId, CancellationToken ct = default);
}
```

`StepResult<T>` (`Succeeded`, `Failed(code, message)`, `Retry(reason, delay)`), `StepOutcome<T>` (`Value` or `Error`), `EventOutcome<T>` (`TimedOut`, `Value`), `WorkflowOutcome<T>` (`Status` ∈ `Completed`, `Failed`, `Cancelled`, `TimedOut`, plus `Value` or `Error`) are records. Step failures never reach workflow code as exceptions. A step body that throws `PermanentJobFailureException` is a `Failed` step with that exception's code (no further tries).

Client shapes: `WorkflowStartOptions { BusinessId }` (a run ID when null); `WorkflowStart(RunId, Created)` (`Created` is false when an identical earlier start made the run; a different input, or the same input with another version, queue or timeout, under the same business ID throws `workflow_start_conflict`: the start fingerprint, domain `runwick.workflow-start.v1`, covers all four; the input part is the digest of the input's canonical JSON, domain `runwick.workflow-input.v1`, so property order does not matter); `SignalReceipt(RunId, MessageId, Disposition)` with `Accepted`, `Duplicate` (same message ID, whatever the body) or `RunClosed` (terminal run, nothing stored); a signal to an unknown run throws `workflow_not_found`. `WorkflowStatus` carries name, version, business ID, state, error and times. Refusals are `WorkflowException(Code)`. `WaitForResultAsync` polls until `completed` or `failed`.

A store without workflows (Redis until its B4 lands) refuses `AddWorkflow` at start-up with `workflows_unsupported`.

Registration: `builder.AddWorkflow<TInput, THandler>()`. A run is pinned to `(name, version)` at start. A worker reserves an activation only for a version it registered (§10); the claim's `workflow_version_unsupported` check stays as a second line.

B3 adds to `IWorkflowContext`: `WaitForEventAsync(eventName, timeout, correlationId)`, `WaitForAnyAsync`, `WaitForAllAsync`, `ReadEventAsync` (§7), `RunJobAsync`, `TryRunJobAsync`, `RunWorkflowAsync`, `TryRunWorkflowAsync`, `ContinueAsNewAsync` (§9) and `Patched` (§10); to `IWorkflowClient`: `CancelAsync` and the optional `correlationId` of `SignalAsync`; `[WorkflowTimeout]`, `WorkflowStartOptions.Timeout` and `IWorkflowCleanup<TInput>.OnAbandonedAsync(input, wf, AbandonReason, ct)` (§8); `EventSpec`, `EventMatch`, `EventMatches`; `SignalDisposition.Retired`; `WorkflowStatus.CleanupState` and `SuccessorRunId`. `TryRunJobAsync` returns `StepOutcome<bool>` (`Value` true on success). `WaitForResultAsync` returns `Cancelled` and `TimedOut` outcomes and follows a continuation chain.

## 4. Run states

`ready` → `running` → (`waiting` | `ready` | `completed` | `failed` | `needs_attention` | `cancelled` | `timed_out` | `continued`). The last five, with `completed`, are terminal; `needs_attention` is not (a deadline or a cancellation still ends it, §8).

- A `StepAsync` whose step returns `Failed`, or exhausts its retries, parks the run in `needs_attention` with the step's code. `TryStepAsync` returns the failure to the handler instead.
- A handler that throws is an orchestration fault: the activation job is retried under its own job retry policy; on exhaustion the run is `failed` with code `workflow_handler_failed`. A `PermanentJobFailureException` thrown by the handler fails the run at once with its code and message, as for any job. A handler that returns after a wait suspended the invocation (a forgotten `await`) parks on that wait; it does not complete the run.
- `StepResult.Retry(reason, delay)` and thrown exceptions inside a step body are retried up to the step's attempt budget (default 3). A retry with a delay of 1 s or more parks the run with a timer activation; a shorter delay retries inside the same activation.

## 5. PostgreSQL storage (B2, schema revision 34)

Migration `0002_workflows` adds tables only. No job data is rewritten, so a revision-33 store upgrades in place (decision 8). No foreign keys (v0.3.0 rule); each command checks its links.

| Table | Key | Purpose |
|---|---|---|
| `wf_runs` | `run_id` | application, name, version, queue, business_id, state, revision, activation_seq, owner_attempt, owner_job, input, result, error_code, error_message, created_at, updated_at, completed_at |
| `wf_bindings` | `(application, name, business_id)` | start deduplication; holds run_id and the input digest |
| `wf_steps` | `(run_id, step_id)` | step_id = hex of identity digest; ordinal, kind, name, key, occurrence, digest, state, result, error_code, error_message, attempts, created_at, completed_at |
| `wf_step_attempts` | `(run_id, step_id, attempt)` | started_at, ended_at, outcome, error_code |
| `wf_waits` | `(run_id, wait_id)` | kind (`event`, `sleep`, `retry`), event_name, due_at, state (`open`, `resolved`, `timed_out`), message_id, created_at, resolved_at |
| `wf_inbox` | `(run_id, seq)` unique `(run_id, message_id)` | event_name, payload, accepted_at, consumed_by_wait |
| `wf_attributes` | `(run_id, name)` index `(name, value)` | run attributes |

B3 columns: `wf_runs` adds `activation_job` (the job of the current ready activation), `deadline_at`, `abandon_reason` (`cancelled`, `timed_out`), `cleanup_state` (`completed`, `failed`), `cleanup_error`, `parent_run_id`, `parent_wait_id`, `predecessor_run_id`, `successor_run_id` and `chain_depth`. `wf_waits` adds the kinds `read`, `any`, `all`, `member`, `job`, `workflow`, the state `retired`, and `correlation_id`, `group_id`, `child_id`, `result`, `error_code`, `error_message`. `wf_inbox` adds `correlation_id`. `wf_child_jobs (application, job_id)` holds one row per unfinished child job (§9).

B3 part 2 columns and tables: `wf_runs` adds `generation` (starts at 1, §13.6), `paused_at`, `source_run_id`/`source_kind` (`fork`, `edit`)/`source_step_id` (the run a fork or an edit came from), and the compensation columns `compensation_state` (`requested`, `completed`, `failed`), `compensation_steps` (target step IDs), `compensation_error`, `prior_state` (the state the run returns to). `wf_steps` adds `generation` (the run generation that wrote the step). `wf_superseded (run_id, command_id, record_kind, record_id)` keeps every step (`step`) and wait (`wait`) row a retry, supply or rerun replaced, as a JSON copy of the whole row with its generation. `wf_history (run_id, command_id)` holds one row per applied operator command: operation, actor subject, display name, scheme and reason, expected and resulting revision, generation, details and time.

Indexes: primary keys, `wf_inbox (run_id, message_id)` unique, and `wf_attributes (name, value, run_id)`. Every engine query reads one run by `run_id`, so no plan guard is needed (PLAN-04 lists `wf_inbox` as keyed by run). The attribute index serves only the operator filter (§14.4); the engine reads and writes attributes by the primary key, so PLAN-04 lists `wf_attributes` as a filter index rather than guarding it: a misjudged plan there costs one slow operator page, never a stalled claim. The list index `wf_runs (application, state, created_at)` arrives with the management reads in B5.

`ordinal` is the step's position among the step calls of the invocation that saved it, kept for reading only. A renamed or removed step is caught by the skipped-history rule of §2.4; the digest catches a changed result type at the same identity. `state` is `pending` for a compensatable step whose body has not saved a result (§2.5). Wait IDs use the same identity digest with kind `event` (name = event name), `sleep`, or `retry` (name = step ID, occurrence = the try number).

## 6. Tests required at B2

WF03–WF07 parts that apply to PostgreSQL, plus:

- **First proof.** Start an order workflow; step `charge` saves; the worker is killed after the save; another worker resumes and does not run `charge` again; the run parks on `approval`; with one execution slot an unrelated job finishes during the wait; a signal resumes the run; it completes; the stored history explains every step.
- **Suspension cases.** `catch (Exception)` around a wait, `try/finally` around a wait, a parallel `Task.WhenAll` where one branch waits while two step bodies run, an event that arrived before the wait (synchronous completion), a delayed event.
- **Fence.** A stale attempt's step save and park are rejected after another attempt claimed the run.
- **Signal race.** A signal committed while the run is `running` is consumed by the next wait in the same activation; a signal while `waiting` creates exactly one activation; a duplicate message ID is reported `duplicate` and creates nothing.
- **Timer.** A wait with a timeout that times out; an early event followed by the stale timer job finishing as a no-op.
- **Mismatch.** Changing a step name between activations parks in `needs_attention` with `workflow_replay_mismatch`.

## 7. Generic waits and signals (B3)

### 7.1 Addresses

An **address** is an event name plus an optional correlation ID. `SignalAsync(runId, eventName, payload, messageId, correlationId)` stores the message in the run's inbox with its address, in acceptance order (`seq`). A message only satisfies a wait for exactly its address. Store time decides every race: a message accepted before a wait's cutoff can answer it; at equality the timeout wins.

### 7.2 Waits

- `WaitForEventAsync<T>(eventName, timeout, correlationId)` is a one-shot wait. Its ID carries the correlation ID.
- `ReadEventAsync<T>(eventName, timeout)` reads the next message of a stream (FIFO, kind `read`). The cursor is the consumption link on each inbox row (`consumed_by_wait`): a read takes the oldest unconsumed message of the stream. A timed-out read consumes nothing, so a later message satisfies the next read.
- `WaitForAnyAsync(name, members, timeout)` and `WaitForAllAsync(name, members, timeout)` register one durable **group**: a group row (kind `any` or `all`) plus one `member` row per address, written together. 1 to 16 members, no address twice; an invalid group throws at the call, before any write. Members of any group match in acceptance order. An any-group resolves on its first member and retires the others. An all-group records each match without waking the run and resolves when no member is open. A timeout closes the group as `timed_out`, retires its open members and returns `TimedOut` (an all-group also returns the members matched so far). On replay the saved member set must equal the code's member set, otherwise the run parks in `needs_attention` with `workflow_replay_mismatch`.

### 7.3 Signal handling

Under the run lock, in this order: unknown run → `workflow_not_found`; terminal run → `RunClosed`; known message ID → `Duplicate`; an address with no open wait whose earlier wait was a group member or a correlated event wait is **retired** → `Retired`, nothing stored; otherwise the message is stored → `Accepted`. Only when the run is `waiting` does the signal also deliver: it resolves the oldest open wait for the address that is not yet due (`event`, `read` or `member`), closes a group as described above, and makes the run `ready` with one new activation, except for a partial all-group match. While the run is `ready` or `running` the message is only stored: the next replay matches it, and a park that finds an unconsumed message for one of its open addresses does not park (§2.2).

## 8. Cancellation and whole-run deadlines (B3)

- **Deadline.** `[WorkflowTimeout(Days, Hours, Minutes, Seconds)]` on the input, or `WorkflowStartOptions.Timeout`, which wins. At start `deadline_at` is store time plus the timeout, and a deadline activation (`Deadline = true`) is staged for that instant. The deadline activation does not run the handler: it latches `timed_out` (if the store clock is not yet there it throws, and the job retries).
- **Cancel.** `IWorkflowClient.CancelAsync(runId)` latches `cancelled`. It returns false for a terminal run and throws `workflow_not_found` for an unknown one.
- **First reason latches.** `abandon_reason` is written once; a later cancel or deadline changes nothing. A deadline wins over `needs_attention` once due.
- **Waking.** Latching a reason on a `waiting` or `needs_attention` run makes it `ready` with a new activation; a `ready` run keeps its queued activation. A `running` owner finds the reason itself: while the handler runs, the activation polls the store every second and at the deadline (latching `timed_out` when due). It then sets the latch, cancels the handler's `CancellationToken`, lets step bodies that are already running finish and saves them (a body that ignores cancellation keeps the slot until it ends), and runs the cleanup in the same activation. A park, a finish or a continuation that finds a latched reason does not happen; the activation reloads and runs the cleanup. A late successful result therefore never replaces the reason. Once the reason is latched no new step body or retry try starts, including bodies queued behind the 32 running ones, and no `pending` row (§2.5) is written for a body that never started; the latch is checked right before a body starts, so an abandonment after that check reaches the body only through its cancelled token. An activation claimed after the run's deadline (queued behind it) latches `timed_out` before the handler runs and goes straight to the cleanup.
- **Cleanup.** An activation that claims a run with a reason calls `OnAbandonedAsync` when the handler implements `IWorkflowCleanup<TInput>`. Its steps (kind `cleanup`) and waits have identities of their own, are checkpointed like any step and replay after a crash, so the logical cleanup happens once. It may park (a retry, a sleep); it cannot continue as new (the cleanup is recorded `failed`). It runs under its own budget: step attempt budgets as usual, and the activation job's executions for orchestration faults.
- **Waking.** Latching a reason on a `waiting` or `needs_attention` run makes it `ready` with a new activation; a `ready` run keeps its queued activation. A `running` owner finds the reason itself: while the handler runs, the activation polls the store every second and at the deadline (latching `timed_out` when due). It then sets the latch, cancels the handler's `CancellationToken`, lets step bodies that are already running finish and saves them (a body that ignores cancellation keeps the slot until it ends), and runs the cleanup in the same activation. A park, a finish or a continuation that finds a latched reason (or a deadline due on the store clock, which it latches) does not happen; the activation reloads and runs the cleanup. A claim latches a due deadline too, before it returns the snapshot, so an activation that starts after the deadline runs only the cleanup. A late successful result therefore never replaces the reason. Latching a reason retires the run's open waits (`retired`): their timers end as no-ops and a later message wakes nothing; the cleanup's own waits are new.
- **Cleanup.** An activation that claims a run with a reason calls `OnAbandonedAsync` when the handler implements `IWorkflowCleanup<TInput>`. Its steps (kind `cleanup`) and waits have identities of their own, are checkpointed like any step and replay after a crash, so the logical cleanup happens once. It may park (a retry, a sleep). It runs under its own budget: step attempt budgets as usual, and the activation job's executions for orchestration faults.
- **Outcome.** The run ends `cancelled` (`workflow_cancelled`) or `timed_out` (`workflow_timed_out`). `cleanup_state` is `completed`, `failed` (with `cleanup_error`, e.g. an exhausted cleanup step) or null when there is no cleanup. `WaitForResultAsync` returns `Cancelled` or `TimedOut` with that code; the message notes a failed cleanup.

## 9. Children and continuation (B3)

- **Child job.** `RunJobAsync(name, job)` is a wait of kind `job`. The park that first registers it stages the job with the store's caller-transaction dispatch, saves its ID on the wait and writes a `wf_child_jobs` row, all in the park transaction, so there is exactly one child per wait and the parent holds no slot while it runs. The recovery pass (§11) finds child jobs that reached `succeeded`, `failed` or `cancelled`, deletes the link row and answers the wait in one transaction, waking the parent if it is parked. A failed or cancelled child answers `workflow_child_failed`. `RunJobAsync` parks such a failure in `needs_attention`; `TryRunJobAsync` returns it.
- **Child workflow.** `RunWorkflowAsync(name, input)` is a wait of kind `workflow`. The park creates the child run (pinned to the newest registered version, business ID `<parent run ID>/<wait ID>`, `parent_run_id` and `parent_wait_id` set) with its first activation in the same transaction. The child's terminal finish answers the parent's wait (result bytes, or the child's error code) and wakes the parent in the child's finishing transaction (locks: child, then parent). `needs_attention` is not terminal, so the parent keeps waiting.
- **Version of a child or successor.** Both run the newest registered version of the workflow name of the input given, even when the input is an older version's type: its JSON must bind to the newest input type, and the newest version must return the result type the caller reads (the child's declared type, or the running run's for a successor), or the call throws `ArgumentException`. A child's input is serialized under the limit it must meet (256 KiB for a workflow, the 1 MiB job payload limit for a job) before its digest is taken. A client start keeps the newest version of the input's own type.
- **Children are independent.** Cancelling or timing out a parent does not cancel its children. A child that finishes after its parent ended only closes the wait.
- **Continuation.** `ContinueAsNewAsync(next)` latches; the activation then, in one transaction: creates the successor (same workflow name, newest version, same business ID, `predecessor_run_id`, parent link copied, `chain_depth` + 1, its own deadline from the definition), moves the business binding, copies the attributes, moves unconsumed inbox messages once in their order (keeping message IDs and acceptance times; the old rows are marked `continued`), and ends the old run `continued` with `successor_run_id`. A message ID is a duplicate for every member of the chain: a resend of a message an earlier member consumed answers `Duplicate` at the successor. A chain has at most 10,000 runs (`workflow_limit_exceeded` at the call). Signals to the old run ID answer `RunClosed`. `WaitForResultAsync` follows the chain.

## 10. Versions and patches (B3)

- **Capability filter.** The activation job's payload version is the **capability number** of the run's `(name, version)`: 1 + (the first 4 bytes of a domain-separated canonical digest of name and version, mod 2³¹ − 2). The activation job type has one decode route per registered workflow version, so a worker advertises exactly those numbers and the store's existing reservation filter never gives it an activation of another version. The run stays `ready` with a pending activation job, visible in the job lists, until a worker with that version runs. Two registered versions with the same number are refused at registration (`invalid_workflow`). A collision with a version the worker did not register is still stopped by the claim (`workflow_version_unsupported`).
- **Patches.** `wf.Patched(changeId)` returns a recorded decision. The first call in a run decides: true when the run has no saved history beyond this point (nothing saved that this invocation has not yet replayed), false otherwise. The decision is saved as a step row of kind `patch` (result `true` or `false`) before any later effect of the invocation is saved, and later calls return it.

## 11. Recovery pass (B3)

Each worker of an application with workflows runs one bounded pass about every second (not while draining). Every repair runs in its own transaction and rechecks under the run lock, so several workers can run it without a leader.

1. One page of up to 100 child links from `wf_child_jobs` in job-ID order (a cursor per pass, restarting after the last page); a finished or missing job is delivered (§9). The delivering transaction reads the job's state again (locked; on Redis guarded by its revision), so a child retried meanwhile is not delivered as failed.
2. Up to 100 runs whose deadline is due with no reason latched, from a partial deadline index, get `timed_out` (§8).
3. One page of up to 100 active runs (`ready`, `running`, `waiting`, `needs_attention`, a partial index) in run-ID order; the cursor moves on each pass and restarts after the last page. A `ready` run whose current activation job (`activation_job`) or a `running` run whose owner job is finished or gone gets a new activation with the next activation sequence. A compensating run of a finished run (§13.5) is repaired like any other; only a terminal run is skipped.
4. One page of up to 100 open waits that are due (by due time, a cursor per pass): a wait of a `waiting` run whose timer job (`timer_job`, recorded when the park staged it) is finished or gone gets a new timer activation at the current activation sequence. On Redis the page comes from the overdue index.

After a successful repair the next full pass finds nothing to do.

## 12. Tests and deviations (B3 part 1)

`tests/Runwick.Postgres.Tests/WorkflowLifecycleTests.cs` covers WF36 (any-group winner by acceptance order with early signals, retired losers, one continuation, explicit timeout), WF37 (all-group partial progress across a worker restart without a wake, duplicate and retired deliveries, timeout with partial matches, invalid groups, changed membership on replay), WF38 (FIFO reads, a timed-out read that consumes nothing, correlated replies and retirement), WF08 (cancel of a parked run with a checkpointed cleanup, cancel of a running body that ignores cancellation, exhausted cleanup, a deadline that fires after cancellation; deadlines on a parked, a running and a needs-attention run), WF09 (child jobs and workflows at one execution slot, failures through the `Try` forms, three children in a `Task.WhenAll`), WF10 (capability filter, patch decisions, a three-run continuation chain) and the recovery pass.

Deviations and limits, to revisit:

- Children started inside one `Task.WhenAll` are created one per activation: the first child's park latches the invocation, so the later calls start nothing (24 §2.1). They still run without holding a slot.
- The FIFO cursor is the per-message consumption link, not a separate per-stream number.
- Child job outcomes are delivered by the recovery pass, so a parent wakes up to about a second after its child job ends. Child workflows wake their parent at once.
- The running-owner poll (1 s), the recovery interval (1 s) and page size (100) are fixed.
- WF12 (caller-transaction starts) and the operator controls are in part 2 (§13, §14); caller-transaction steps are not built. Killing a worker during cleanup is covered only by the general retake rule (§2.3), not by its own test.

## 13. Operator controls (B3 part 2)

An internal core service, `IWorkflowControl` (registered by the first `AddWorkflow`), is what B5's management session, HTTP API, CLI and dashboard will call. It has no endpoint of its own yet.

### 13.1 Commands, receipts and history

Every command is a `WorkflowCommand`: command ID, run ID, expected revision, actor (`ControlActor`: subject, display name, scheme, reason; validated as for job controls), an expected generation where the action needs one (rerun, fork) and an optional expiry. The store applies it through the same receipt protocol as job controls (`storage_commands`, operation `Workflow*`, fingerprint over the canonical body): the transition, a revision bump, one `wf_history` row and the receipt commit in one transaction. The same command ID with the same body replays the stored answer (`Replayed`) and changes nothing; with another body it is a `UniquenessConflict`. A revision (or generation) that does not match is a `VersionConflict` (`revision_conflict`) and changes nothing. Refusals carry a code: `workflow_paused`, `workflow_not_paused`, `workflow_run_closed`, `workflow_abandoned`, `workflow_not_needs_attention`, `workflow_step_not_found`, `workflow_step_not_failed`, `workflow_result_type_mismatch`, `workflow_rerun_blocked`, `workflow_fork_blocked`, `workflow_start_conflict`, `workflow_compensation_in_progress`, `workflow_not_quiescent`, `workflow_step_not_succeeded`, `workflow_compensation_unregistered`, `workflow_step_compensated`, `workflow_limit_exceeded`. A refused command writes no receipt, so it can be resent after the cause is fixed. The reply carries the run's new revision, generation, state, an effect word and, for fork and edit, the new run ID.

Deviation: operator history is the per-run `wf_history` table, not `management_audit`, whose released operation and target-kind checks do not admit workflow targets. B5 decides whether management audit also records these commands.

### 13.2 Pause and resume

Pause sets `paused_at` on an open run (effect `paused`, or `pause_requested` for a `running` run: its body runs on to its next park or finish). A paused run keeps its waits. Signals are accepted into the inbox and due timers fire, but the wake they cause is held: the run becomes `ready` with no activation job. A claim that finds the run paused holds it the same way. Cancellation and deadlines still apply to a paused run. Resume clears `paused_at` and, if the run is `ready`, stages exactly one activation with the next activation sequence.

### 13.3 Retry a step and supply a result

Both act on a run in `needs_attention` and a step in state `failed`. The failed step row moves to `wf_superseded` and the run becomes `ready` (one activation). Retry runs the step again with a fresh attempt budget: the try number carries on from the superseded attempts (the budget counts from there) and the idempotency key is unchanged (same step, same generation). Supply result writes the step as `succeeded` with the operator's value: the value's declared type name must equal the one in the step digest (`workflow_result_type_mismatch` otherwise), the serialized value must fit the step result limit, and for a void step the value is an explicit empty success (`null`, type `void`).

### 13.4 Rerun from a step, with a preview

`PreviewRerunAsync(run, step)` is read-only (with `fork: true` it plans a fork, §13.5) and lists: the inherited steps (call order before the selected step), the invalidated steps (the selected step and every later one), the event names of waits that will need fresh input (waits created at or after the selected step finished), impacted children, and blockers. Blockers: `run_not_quiescent` (`ready`/`running`), `superseded_chain_member` (`continued`), `run_abandoned`, `active_cleanup`, `compensation_in_progress`, `live_child` (an open child job or workflow wait), `result_delivered_to_parent` (a finished child run), `ambiguous_parallel_cut` (call order and completion order disagree across the cut, as with parallel steps), and `step_not_found`.

`Rerun` needs the expected generation and no blockers. In one transaction the generation advances, the invalidated steps and the later waits move to `wf_superseded` (kept as history, never deleted), inbox messages consumed by those waits are kept but marked consumed by the superseded wait, so a fresh message is needed and the old message ID stays a duplicate, error, result and completion time are cleared, and the run becomes `ready`. A rerun of a completed run is allowed (it is not a child whose parent has the result). Child workflows started after the cut get the business ID suffix `/{generation}` so the new generation starts its own child.

### 13.5 Fork, edit and rerun, compensation, bulk

- Fork (needs the expected generation, the source's current one): a new independent run of the same workflow and version with the source's input and attributes, a new binding under the given business ID (an ID already bound, even to the same input, is `workflow_start_conflict`), and copies of the inherited steps only, each marked with the run it came from (`inherited_from`; reads report them as `inherited`). Waits (timers, child results, timeouts), inbox messages and approvals are not copied: the fork meets them afresh, those before the cut included, and its preview lists their fresh input and children. An inherited step's effect belongs to the source: compensating it in the fork is `workflow_step_inherited`. The source gets a history row and a revision bump, nothing else. A lost reply replays the same new run. Blockers as in the preview, except the in-place ones.
- Edit and rerun: a new run pinned to the source's version with a replacement input (its type must be the workflow's input type), the source's attributes and a link to the source (`source_kind = edit`). It reuses no step.
- Compensation: a handler opts in with `[Compensates("step name")]` (repeatable) and `IWorkflowCompensation<TInput>.CompensateAsync(input, CompensationTarget, wf, ct)`; registration fails if one is present without the other. The command names 1 to 100 succeeded steps of quiescent runs; each must be registered (`workflow_compensation_unregistered`) and not undone already (`workflow_step_compensated`). The run keeps its state for readers (`prior_state`) while activations run `CompensateAsync` once per target; steps and waits inside it are checkpointed with kind `undo` under identities scoped to the target (two targets calling the same undo step each run it) and a target is closed by an `undone` marker, saved only after every step the undo called has finished and been saved (a callback that returns without awaiting one still waits for it); the target's steps saved `pending` (§2.5) can be compensated too. The run then returns to its prior state with `compensation_state` `completed`, or `failed` with the error if an undo fails on its last execution. Nothing runs that the developer did not register.
- Bulk: an explicit, ordered list of up to 200 items, each with its own command (and receipt); only pause, resume, cancel and retry. Each item gets its own status, so a conflict on one does not stop the rest. Resending the list replays the applied items.

### 13.6 Generation and idempotency key

Every step saved records the run generation that wrote it. `IStepContext.IdempotencyKey`, passed to the step overloads that take an `IStepContext`, is the hex digest (domain `runwick.workflow-effect.v1`) of application, run ID, step ID and generation. It is stable across retries, replays and worker loss within a generation and changes on rerun, so an external system sees a rerun as a new request. A compensation target carries the key of the step it undoes.

## 14. Start paths and attributes (B3 part 2)

### 14.1 Staged start

`IPostgresWorkflowStarter.StartAsync(input, NpgsqlTransaction, options)` writes the run, binding, attributes and the first activation job inside the caller's transaction (under a savepoint, as the staged job dispatcher does). Nothing is visible until the caller commits; a rollback leaves nothing. An identical start returns the existing run; a different input under the same business ID throws `workflow_start_conflict` and leaves the caller's transaction usable.

### 14.2 Start intent (outbox and other producers)

`WorkflowStartIntent` (job name `runwick.workflow.start`, version 1) carries the workflow name, the input as JSON, an optional business ID and attributes; `WorkflowStartIntent.For(input, businessId, attributes)` builds one. Its handler starts the newest registered version. With no business ID the job ID is the business ID, so one delivered job starts at most one run however often it is retried. Two deliveries with one business ID start one run. An unknown workflow, bad input or a changed input under an existing business ID fails the job permanently. Through the PostgreSQL and SQLite outboxes the intent is staged like any job and deduplicated at the destination by the start binding.

### 14.3 Schedules

`AddSchedule(key, WorkflowStartIntent.For(...))` starts a workflow per occurrence: each occurrence creates one job, and that job's ID is the run's business ID, so one occurrence starts one run.

### 14.4 Attributes

`WorkflowStartOptions.Attributes` and `wf.SetAttribute` share the rules: at most 16 per run, names 1 to 64 UTF-8 bytes, values up to 256 UTF-8 bytes. The count includes attributes already stored by earlier activations; setting an unchanged value writes nothing. Fork and edit copy the source's attributes. `IWorkflowStore.FindByAttributesAsync` returns run IDs of the application that match every given name/value pair, newest run ID first, at most 200; B5 exposes it.

### 14.5 Tests and limits (B3 part 2)

`tests/Runwick.Postgres.Tests/WorkflowControlTests.cs` covers pause/resume with a held signal and a held due timer, receipt replay and stale revisions (WF35); retry with a fresh budget and the same key, typed and void supplied results; rerun preview, rerun from a later step (inherited prefix kept, new key) and from an earlier one (fresh approval needed, old message a duplicate), the ambiguous parallel cut; fork (WF32) and edit and rerun (WF33); compensation with a fault after the undo (WF34); bulk with per-item outcomes and replay; attributes at start, in the handler, across activations and in the filter (WF44 store part). `WorkflowStartPathTests.cs` covers the staged start, the start intent and a schedule occurrence. `tests/Runwick.Outbox.Tests/WorkflowOutboxTests.cs` covers a start staged twice through each outbox source.

Limits, to revisit: fork is only from the current generation; superseded rows and history are never pruned (retention arrives with B5 cleanup); preview lists are bounded only by the step limit; compensation runs one target per activation pass in list order; HTTP, CLI and dashboard surfaces are B5; SQLite and Redis stores have no workflow support yet.

## 15. SQLite (B4)

### 15.1 Storage

Migration `0005_workflows.sql` (SQLite schema revision 5, 20 §11) creates `runwick_wf_runs`, `runwick_wf_bindings`, `runwick_wf_steps`, `runwick_wf_step_attempts`, `runwick_wf_waits`, `runwick_wf_inbox`, `runwick_wf_attributes` (index `runwick_wf_attributes_value (name, value, run_id)`), `runwick_wf_superseded`, `runwick_wf_history` and `runwick_wf_child_jobs`: the §5 tables column for column, in the SQLite encodings of 20 §3 (UUIDs as 16-byte big-endian BLOBs, instants as epoch milliseconds, `compensation_steps` and the superseded and history rows as JSON text). STRICT, WITHOUT ROWID, no foreign keys. It only adds tables, so a revision-4 store upgrades in place with `migrate`.

### 15.2 Transactions

`SqliteWorkflowStore` runs the same statements as `PgWorkflowStore`. Each engine call is one `BEGIN IMMEDIATE` transaction on the store's writer connection (a `SqliteTransaction`, so the store's own staged paths apply): `ISqliteJobDispatcher` stages the next activation and `ISqliteJobCompletion` settles the current one inside it, exactly as §2.2 requires. The file write lock replaces the PostgreSQL run lock: park, signal, claim and the operator commands serialize on it. Store time is the decision time read after the lock (20 §4.1), so every `now()` of §5–§13 is that one instant. Operator commands use the same receipt frame as job controls (`SqRunner.ExecuteIn`), with `runwick_wf_history` written in the same transaction. Reads that change nothing (`GetAsync`, the rerun preview, the attribute filter, the recovery pass's scans) run on a reader connection. `ISqliteWorkflowStarter.StartAsync(input, SqliteTransaction, options)` checks the caller's connection like the staged dispatcher (20 §8) and starts under a savepoint, so a refusal leaves the caller's transaction usable.

Each workflow transaction takes its lane's admission permit and checks the store and application gates first (maintenance refuses it); a busy write lock (BEGIN or COMMIT refused) rolls back and is retried with back-off. Differences from PostgreSQL: none in behaviour. A long caller transaction on the file delays every workflow transition (as it delays every Runwick write, 20 §8). A deadline is the start's decision time plus the timeout in milliseconds.

### 15.3 Caller-transaction steps (WF12, PostgreSQL and SQLite)

```csharp
// Runwick.Postgres.PostgresWorkflowContextExtensions / Runwick.Sqlite.SqliteWorkflowContextExtensions
Task<T> StepInTransactionAsync<T>(this IWorkflowContext wf, string name, Func<NpgsqlTransaction, IStepContext, Task<T>> body, string? key = null);
Task<T> StepInTransactionAsync<T>(this IWorkflowContext wf, string name, Func<SqliteTransaction, IStepContext, Task<T>> body, string? key = null);
```

A step like `StepAsync` (same identity, digest, replay, attempt budget and idempotency key), except that each try runs in a local transaction Runwick opens on the store's database (PostgreSQL: a producer-lane connection; SQLite: a new connection with the store profile, `BEGIN IMMEDIATE`). The body writes the application's rows on that transaction and returns the step's value. Runwick then writes the checkpoint in the same transaction (step row, every try's attempt row, changed attributes), fenced on `owner_attempt` like every step save, and commits. So the rows and the checkpoint commit together or not at all:

- A body that throws rolls back its rows; the try is a retry or a failure as for any step. A body must not commit or roll back the transaction itself.
- A stale owner fails the fence: `workflow_ownership_lost`, the transaction rolls back with the rows, and the activation ends (§2.3).
- A checkpoint that already exists (an earlier try's commit took effect) refuses the transaction: `workflow_ownership_lost`, and this try's rows roll back.
- A commit whose outcome is unknown (the commit call throws) is resolved before the step returns, after the step's connection is released and behind the run lock (PostgreSQL) or the write lock (SQLite), so the original transaction has ended: this try's checkpoint (state `succeeded`, its try number) exists exactly when the commit took effect. A `pending` row saved before a compensatable step's body proves nothing. Found, the step returns its value; not found, the try fails and is retried. When that read fails too, the outcome stays unknown: the activation ends (`StoreOutcomeUnknownException`, an orchestration fault that is never the last-execution failure of the run, and wins over an ordinary fault a parallel step reported first) and the next activation replays, so the body never runs again before the outcome is known.
- PostgreSQL: the step takes the producer lane's permit like every producer call, and `RESET ALL` runs before the connection returns to the pool, so session settings the body changed do not leak.
- On replay the saved result returns and the body does not run.

Only writes on that transaction qualify; calls to other systems in the body stay at-least-once. On SQLite the transaction holds the file write lock while the body runs, so the body must be short. A run stored elsewhere (another store, or Redis, which has no local transactions) throws `workflows_unsupported` at the call.

### 15.4 Tests

The bodies of `WorkflowTests`, `WorkflowLifecycleTests` and `WorkflowControlTests` live in `tests/Runwick.Harness/Workflows` as abstract classes; each store's test project compiles them and binds the store (`Runwick.Postgres.Tests.WorkflowStoreTests.cs`, `Runwick.Sqlite.Tests.SqliteWorkflowTests.cs`). Their assertion SQL is written for PostgreSQL and rewritten for SQLite by `WorkflowSql`. `SqliteWorkflowTransactionTests` covers the staged start, caller-transaction steps (commit, a failed try that rolls back its write, a stale owner) and the 4 → 5 upgrade; `WorkflowTransactionStepTests` covers the same steps on PostgreSQL.

Limits, to revisit: the ambiguous-commit branch has no fault-injected test; the outbox start test still delivers only to a PostgreSQL destination; a caller-transaction step has no void overload.

## 16. Redis store (B4)

### 16.1 Keys

Layout revision 4 (22 §3.1) keeps a run in `wf:<run>` (the run row as JSON in `doc`, the input bytes, a `cas` change counter and the `owner` attempt ID) and its steps, attempts, waits, inbox, attributes, superseded records and history in one hash each (`wf:<run>:s`, `:t`, `:w`, `:i`, `:a`, `:x`, `:h`, and `:v` for activation timings, §19.4). Per application there are also `wf:bind` (business bindings), the run indexes `wf:ix:*` (§19.7), `wf:kids` (child job → parent wait) and `wf:attrs` (the attribute filter index). Every key carries the application prefix, so workflow keys share the hash slot of the application's job keys and one script can change both.

### 16.2 One transition, one script

Redis has no caller transaction, so the store decides each transition in C# on what one read script returned (`wf_read`, at one application revision, with the Redis server clock) and applies it with one write script (`wf_commit`). The write script first checks guards: the `cas` of every run it read, the `owner` field (the ownership fence of §2.3, checked inside the script), and every binding or child link it read. If any moved, it writes nothing and answers `workflow_conflict`; the store reads and decides again. Then, all or nothing and through the ordinary write protocol (22 §4.1: receipts, intents, recovery, publication), it finishes the current activation job with that job's own Finish receipt (so the worker sees a staged completion, 08 §8.2), creates the new activations, timers and child jobs through the dispatch core, and writes the workflow keys. Park, finish, continue, signal and wake, start, child completion, cancellation, the recovery pass's repairs and every operator control are each one such script.

A signal and a park of the same run therefore serialize as under PostgreSQL's row lock (§2.2): whichever commits second finds the `cas` moved, reads the other's result and decides again. The message is consumed once and the run gets at most one wake.

Operator controls (§13) carry their command receipt in the same script; a refusal decided in C# is answered by the script after the receipt check and the guards, so a replay still wins over a refusal and a refusal writes nothing.

### 16.3 Start paths and limits

There is no `IRedisWorkflowStarter`: nothing can join a caller's transaction (22 §8). `WorkflowStartIntent` jobs work as on PostgreSQL, so the outboxes (14) and schedules start runs on a Redis store. A transition larger than one script may write (22 §4.3: 256 keys, 1,024 after-images, 4 MiB) is refused before any write with `workflow_limit_exceeded` (a control answers `InvalidRequest` with that code).

### 16.4 Differences from PostgreSQL, and tests

- Optimistic check-and-retry instead of row locks. Under heavy contention on one run a transition may be decided more than once; only one decision is written.
- Times are the Redis server clock taken when the transition was read (microseconds), not at its commit.
- A large fork, continuation or rerun can hit the one-script limits above, where PostgreSQL has none.
- If a commit's reply is lost (the script was interrupted, or the connection dropped), the call reports an unknown outcome; recovery finishes the stored intent, the worker resolves the activation job's finish by its receipt, and a resent signal answers `Duplicate`.
- No caller-transaction start. Caller-transaction steps (§15.3) need a PostgreSQL or SQLite store; on a Redis host they are refused with `workflows_unsupported` before any write.

`tests/Runwick.Redis.Tests/RedisWorkflowTests.cs` runs the PostgreSQL cases on Redis through the store-neutral helpers in `tests/Runwick.Harness/Workflows/` (first proof, fence, signal race, timers, replay mismatch, WF03, WF04, WF36/37 groups, WF08 cancel and deadline, WF09 children, WF10 continuation, controls with receipts, WF12 start intents) and adds: an early signal racing a park over 24 runs (one consumption each, activations = starts + parks), a signal commit interrupted after each write (recovery finishes it, the resend is a duplicate, one wake), a fork over the 4 MiB limit, and the layout 3 → 4 upgrade.

## 17. Management (B5)

The operator surface of the plan's "Management API and CLI" section, on PostgreSQL, SQLite and Redis alike. It reuses the job management session (16): the same caller, grant and scope checks, cursors, query budgets, errors, audit table, HTTP guard and CLI model. Nothing here changes ordinary jobs.

### 17.1 Permissions

`Workflows.Read`, `.Start`, `.Signal`, `.Wake`, `.Pause`, `.Resume`, `.Cancel`, `.Retry`, `.SupplyResult`, `.Rerun`, `.Fork`, `.EditAndRerun`, `.Compensate`, `.Bulk`, `.ReadPayload`, `.ReadError`. All are queue-scopable (a run's queue is its activation queue) and in `ManagementPermissions.All` and `QueueScoped`; no preset role grants them (explicit grants only). Job permissions never reach a workflow.

- Read covers seeing a run. A caller without `Workflows.Read` is refused (403); a run outside the caller's queues, or missing, is 404 `workflow_not_found`. A visible run without the action's grant is 403.
- Fork and edit-and-rerun also need `Start` on the queue the new run lands on: the activation queue of the host that serves the request, which can differ from the source run's queue. A host without an activation queue (no workflow registered) refuses both with 400 `workflow_not_registered` and does not offer them.
- A related run's ID is named only when the reader may read that run: the new run of a fork or edit in the source's history (`newRunId`) and in the audit row's `newRunId` detail, lineage, child IDs in previews and in analysis. Otherwise it is left out, never confirmed; the stored records keep it. Bulk needs `Bulk` on each item's queue plus the item's own grant (an item without either reports `forbidden`).
- The activation job (`runwick.workflow.activation`) and the start-intent job (`runwick.workflow.start`, §14.2) refuse the generic job controls: cancel, retry and rerun answer `workflow_activation_job` (HTTP 409), and their payload reveal, an error reveal of one of their attempts (an activation attempt's error is the orchestration exception) and a dispatch of either job name are refused with the same code. A dispatched or retried start intent would otherwise start a run without `Workflows.Start`. Outboxes and schedules still produce start intents; they do not go through management. Use the workflow controls instead.

### 17.2 Reads

All reads are bounded: pages of at most 200 with keyset cursors sealed to the application, the route, the filters and the caller's queue set (16 §2), and a store budget of 1 s per statement (PostgreSQL `statement_timeout`, SQLite and Redis by count and time) that answers 503 `query_budget_exceeded`, never a partial page. No read model carries input, results, error messages, keys or reasons; those come only through a reveal (§17.4).

- Types: every registered or stored name and version with queue, active and total run counts, the actions it supports and its undoable steps.
- List and stats: filters queue, name, version, state, open wait kind, attention code and creation window; newest first by `(created_at, run_id)`. Stats are exact counts by name, version, queue, state and attention code with the oldest run's age.
- Detail: identity, state, revision, generation, paused flag, business ID, deadline, elapsed and active time, open waits (an `any` or `all` group with its `members` and how many `received` a message), attributes, lineage (parent, predecessor, successor, source), whether a result or error exists, and the actions the caller may take now.
- Steps, step detail (attempts and superseded generations) and history (operator commands).
- Steps, history and their cursors: a steps cursor is sealed to the run's generation, so after a rerun an old cursor is refused (`invalid_cursor`) instead of returning the new generation's steps as the next page of the old one.
- Lookup (`POST workflows:lookup`): by name and business ID, or by up to the attribute filter limit (§14.4), in the body so no business value reaches a URL. The attribute lookup filters by the caller's queues in the store, before its limit.
- Rerun preview (§13.4) and `POST workflows:preview` for fork, edit-and-rerun, rerun, compensate and bulk: read-only, under the grants the action needs. The impacted children list only child runs the caller may read (`Workflows.Read` on their queue, one read for all) and child jobs it may read (`Jobs.Read` on theirs: each distinct job checked once, at most 100 for a queue-scoped grant, the rest left out). A fork preview is planned by the store with the fork command's own plan: no in-place blockers (`run_not_quiescent`, `superseded_chain_member`, `run_abandoned`, `active_cleanup`, `compensation_in_progress`, `live_child`, `result_delivered_to_parent`), and fresh input and children from every wait of the run, since the fork copies none (§13.5). A compensate preview offers the steps the store accepts: succeeded or `pending` registered steps of this run (not inherited) not yet undone in this generation, with `compensation_in_progress` or `run_not_quiescent` when the run cannot take it now; a finished compensation leaves the action offered for the rest. A bulk preview item for a retry without a step carries the run's only failed step as `stepId`, or the blocker `step_required` when it has none or several; each run is read once and a stale item is not read.
- Compare: two sides (pinned version and/or creation window) of one name: run counts, state and attention-code distributions, completion rate, p50 and p95 duration of completed runs, deltas, and the list query that drills down into each side. Durations come from at most the newest 1,000 runs per side; `coverage` says how many were read. `steps` aligns the steps of the newest 20 completed runs per side (detail kept) by kind and name, a keyed step's occurrences grouped and its key never shown: runs that have it, the median summed try time (withheld below 5), and `same`, `new`, `removed` or `contract_changed` (the recorded result types differ). There is no dependency graph to compare: the stores record no edges, only times.
- List summaries carry `dueAt`, the earliest due time of a waiting run's open waits. `overdue=true` lists waiting runs with an open wait more than one minute (the gauges' grace, §19.2) past due, filtered in the store. Stats carry `overdue` (the same count from the gauges' indexed sample, narrowed to the caller's queues; null when the query filters by name, version or window) and, with `bucket` (HTTP `bucketSeconds`) plus `from` and `to` (at most 200 buckets), a `series` of runs created per bucket by their state now, counted on the created-order index.
- Analysis reads at most 50 child workflow IDs (hidden and expired ones count); their run rows decide which get a full read. Analysis: from stored timestamps only (step attempts, back-off gaps, waits), the run's time split into active, waiting, back-off and unexplained, longest delays first, the data gaps it could not explain (`activation_latency_not_recorded`, `inherited_steps_timed_in_source_generation`, `overlapping_intervals`) and, on request, the median duration of completed runs of the same version.

A run whose detail retention removed (§17.6) still lists and reads (`detailExpired`), but steps, step detail, history, analysis and reveals answer 410 `detail_expired`.

### 17.3 Commands

Start, signal, wake, pause, resume, cancel, retry, supply-result, rerun, fork, edit-and-rerun and compensate map to `IWorkflowControl` (§13) and so to one store transition with its command receipt and history row. Every applied operator command also writes one `management_audit` row in the same transaction or script, with the command ID, actor, reason, expected and resulting revision, target `workflow`/run ID and details (effect, step, wait, new run, generation). A replay writes neither again.

- Commands carry a command ID, the expected revision and (for rerun, fork, edit-and-rerun) the expected generation. A moved revision answers 409 `stale_revision`, a moved generation 409 `stale_generation`; other refusals answer 409 with the store's code.
- Rerun, fork, edit-and-rerun, compensate and a CLI cancel need an explicit acknowledgment (`acknowledge: true`, CLI `--confirm`). Supply-result, rerun and compensate need a reason.
- Start is deduplicated by business ID (derived from the command ID when none is given): 201 created, 200 reused. Signal is deduplicated by message ID: 202 accepted, 200 buffered or duplicate. Neither writes a management audit row (ingress, as in the plan).
- Wake resolves an open sleep of a waiting run; any other wait is `workflow_wait_not_open`.
- Pause and cancel of a running body answer 202 (a cooperative request); the body has not stopped.
- Bulk (at most 200 items; a CLI file and the dashboard hold up to 100; each with its own command ID, revision and optional generation): pause, resume, cancel or retry, applied one by one in order. If the request is cancelled part-way, the items already applied keep their answers and the rest report `not_attempted`.

### 17.4 Values and reveals

A management signal (by run ID or business ID) is checked against the open wait for its event name: an event, read or member wait stores its declared payload type (`wf_waits.event_type`, the CLR full name; Redis wait doc `EventType`), and a payload that does not bind to it with the run serializer profile, or whose type is not loaded in the management host, is 400 `workflow_signal_type_mismatch`, before anything is stored. A signal for an address with no open wait (an early message) has no contract to check yet and is accepted on JSON syntax and size alone. Engine and client signals are not checked here. A signal may name the wait it is meant for (`waitId`): it is then refused with 409 `stale_wait` unless that wait is still open with the same event name and correlation ID, so a mistyped correlation is not buffered for another address; a resend of a message already stored skips this check and gets the store's answer. The check runs just before the store's signal, not inside it (§18.10).

Supply-result binds the JSON to the step's recorded result type (`wf_steps.result_type`, the CLR type's full name, written at the step's save) with the run serializer profile (`runwick.json` v1, strict numbers); JSON that does not bind is 400 `workflow_result_type_mismatch`, more than 256 KiB is `workflow_limit_exceeded`, and a void step takes only `null`. A step saved before B5 has no recorded type and refuses a supplied value.

`POST workflows/{id}/payload:reveal` (input, result, event by inbox sequence, step result, wait result) and `…/error:reveal` (run error, cleanup error, compensation error, step or wait error message) select the target in the body. The audit row (`RevealPayload`/`RevealError`, target kind `workflow`, details `{target}`) commits first, in a transaction that also checks the run still exists and its detail has not expired; only then are the bytes read and returned.

### 17.5 HTTP and CLI

Routes, all under `{prefix}/v1`: `GET workflowtypes`, `GET workflows`, `GET workflows/stats`, `GET workflows/compare`, `POST workflows:lookup`, `GET workflows/{id}`, `GET workflows/{id}/analysis`, `GET workflows/{id}/steps`, `GET workflows/{id}/steps/{stepId}`, `GET workflows/{id}/history`, `GET workflows/{id}/steps/{stepId}/rerun-preview`, `POST workflows:start`, `POST workflows/{id}/signal`, `POST workflows:signal`, `POST workflows/{id}/{wake|pause|resume|cancel|edit-and-rerun|compensate}`, `POST workflows/{id}/steps/{stepId}/{retry|supply-result|rerun|fork}`, `POST workflows:bulk`, `POST workflows:preview`, `POST workflows/{id}/payload:reveal`, `POST workflows/{id}/error:reveal`. Errors, antiforgery, no-store, rate classes and body limits are spec 16's; lookup and preview are rated as reads; start, edit-and-rerun and supply-result accept bodies up to 272 KiB (the 256 KiB value plus the envelope). No business ID, key, reason or input appears in a URL.

The CLI's `runwick workflows` commands are listed in 19 §2.

### 17.6 Retention

Workflow detail expires with the job detail classes (17): `job_detail_completed` covers runs that ended `completed`, `cancelled` or `continued`, `job_detail_failed` those that ended `failed` or `timed_out`, with the same horizons, counted after `completed_at`. An expired run keeps its row (identity, state, error code, lineage, times), its attributes and its business binding; it loses its input, result, error texts, steps, attempts, waits, inbox, superseded records and history, and gets `detail_expired_at`. Never expired: an open, paused or compensating run, a child whose parent is still open, and a chain member whose successor's detail has not expired yet. A detail batch has one budget (17 §4.1): the runs get the rows and detail bytes the jobs left (input, result, step results and inbox payloads count; at least one item per batch). `WaitForResultAsync` on a completed run whose detail expired throws `detail_expired`; `RunRow.DetailExpiredAt` says when. Job history (17 §3.2) keeps a job that is still linked as an undelivered workflow child. On Redis the expiry runs first in the same cleanup call, one guarded script per run (the parent and successor are read through the guarded reader), from a stored cursor per class (`wf:ix:sweep`) so protected runs never hide later ones; the batch's stored progress counts the workflow deletions.

## 18. Dashboard (B6)

The dashboard (21) shows and operates workflows through the management session of §17, with its own antiforgery token, command ID and 303 pipeline. Its store reads are the session's (§17.2) and the job and schedule reads of 16 with the additions in §18.7. Nothing here changes ordinary jobs, except the activation job's labelling and its exclusion from the default job list (§18.7).

### 18.1 Access

A Workflows navigation group appears only for a caller with `Workflows.Read` on some queue. Each action button needs its own permission (`can.wfPause`, `can.wfRetry` and so on, one per §17.1 permission); the server checks every request again. A caller without `Workflows.Read` gets 403 on every workflow page and POST (start is checked before the run is made), and the audit page lists and counts workflow rows only for runs in the queues the caller's `Workflows.Read` covers: the list and the stats filter in the store query before the limit and the counts, so totals, operation names (including the shared reveal operations) and actor counts never reflect workflow activity on other queues, and the audit cursor is sealed to that queue set. Settings lists the caller's own grants, workflow ones with the others.

### 18.2 List

`/workflows`: counts by state with the age of the oldest (exact, from the stats read), overdue wakes, state chips with an "overdue wake" chip (`overdue=1`), a needs-attention shortcut, filters (name, version, queue, waiting kind, attention code, range) and keyset paging. A run that is waiting shows its state and age as normal, not as a fault; a long sleep is expected. Only a run more than a minute past its due time is marked overdue. The business-ID and attribute lookup posts its values in the body (`workflows:lookup`) and shows results in the page only. Start posts name, version, JSON input and an optional business ID. Bulk (pause, resume, cancel, retry; at most 100 runs, the preview too) previews the selection per item, sends each item with its own command ID and revision (a retry with the failed step the preview named; a run with none or several is left out as `step_required`), and reports each item's outcome; "Retry the unresolved" resends the same command IDs.

### 18.3 Definitions

`/workflows/definitions`: per name and version the live, waiting and attention counts, the oldest open run, and the live workers that can run it (from worker detail; needs `Capacity.Read`, else the page says so). A version with live runs and no capable worker is a warning. Versions are code: nothing here edits them.

### 18.4 Compare

`/workflows/compare`: two sides (version and/or period) of one workflow with run counts, state and attention-code distributions, completion rate, p50 and p95 and their deltas (with the percentage where the baseline is not zero), the comparison's notes, each side linking to its runs, and the steps aligned by kind and name with new, removed and changed-contract steps marked (§17.2).

### 18.5 Run

`/workflows/{id}`: identity, state, a one-line "what next" (waiting for input, sleeping until, overdue, queued, running, paused, needs an operator), open waits (kind, event contract, deadline; a group shows how many of its members received a message), lineage, the steps (a merge prop: "Load more" appends), a waterfall of steps and waits with back-off tinted, an ordered graph (order of reach; no declared dependencies exist) and a keyboard-accessible table of the same steps, bottlenecks (analysis: time by cause including activation queue delay, the critical path with tied joins, a provisional note while the run is open), operator history and audit. The step page shows each attempt's process usage where recorded (whole process, never the step's alone). Operator signal: for an open event wait, a JSON payload sent with the wait ID and revision shown; the session refuses it (`stale_wait`) unless that wait is still open at the event name and correlation sent (§17.4). The command ID is the message ID, so a resend is a duplicate. An answer of `run_closed` or `retired` stored nothing and is shown as not applied. The audit card shows operation, actor and time, never the reason. An expired detail shows identity, state and times only.

### 18.6 Step and actions

`/workflows/{id}/steps/{stepId}`: the step, its attempts (outcome and error code), the records earlier generations replaced, and a note on whether a retry repeats an effect. Retry, supply result, rerun, fork, edit and rerun, compensate, pause, resume, cancel and wake are dialogs. Each one reads its preview (`workflows:preview`) for the revision on screen and reloads it when that moves (and asks for the acknowledgment again); a dialog without a preview keeps the revision and generation it opened at, and when a poll moves the run it says so and sends nothing until the operator takes the new state. Compensation always sends the chosen steps (1 to 100). An unanswered start keeps its command ID on the page across dialog openings, until it is applied or the body changes. "Load more" replaces the steps instead of appending when the run's generation moved or the cursor was refused (the run and steps are separate reads). It asks for the reason or acknowledgment §17.3 requires, sends once (the same command ID is reused only for an identical body, so Resend after an unknown outcome is safe), and shows a stale revision or generation as a message with a refreshed preview. Edit and rerun loads the current input only through an audited reveal; the editor then holds it in the dialog and nowhere else.

### 18.7 Existing pages

- Overview: workflows in progress, waiting, needing attention and overdue wakes (from the stats read), and a chart of the runs created in the range in 24 buckets by their state now (an exact count, `series`).
- Runs and Run: activation jobs are left out of the job list in the store query by default (`activations=show` lists them, so every page is full), labelled, and their cancel, retry, rerun and reveal are off. The job read of an activation carries `workflowRunId`, decoded from its payload in the store (no other payload field leaves it) and shown only to a caller with `Workflows.Read` on its queue; Run links to that run.
- Schedules: a schedule whose job is the start intent (§14) shows the workflow it starts (`workflow`, decoded from the payload template in the store) and links the newest 20 occurrences to the runs they started (each occurrence's job ID is its run's business ID unless the template sets one).
- Jobs and Job: the activation job type is explained, with dispatch, retry-failed and cancel-pending off.
- Queues: runs parked per queue, with the note that a parked run holds no job and is not backlog. Workers and Worker: the versions each worker can run and a warning for a version no live worker can run.
- Store: run counts by state; on PostgreSQL the diagnostics also give the workflow tables' total size (`workflowTables`, every `wf_*` table with its indexes). SQLite and Redis report whole-store sizes only, so no workflow figure there. Retention: the statement that an active run is never pruned. Audit: a `workflow` target kind. Notifications: runs needing attention in the last 24 hours. Status pages: Workflows is a home target.

### 18.8 What never reaches a prop

Input, results, error messages, reasons, event payloads and business values from a reveal are never in the initial HTML, page props, history state or a poll response. A reveal is a plain JSON POST whose answer the client keeps in component state until the dialog closes. A business ID may appear in a run page because it is an identity, not content.

### 18.9 Polling

Visible pages poll their own props (5 s by default, the reader's choice, 60 s after failures, none in a hidden tab); an expired or denied read shows as a state, not a stale page. The list's counts and each run's open waits come from the same read as the rows.

### 18.10 Not claimed

No link from a child job started by a step to its run. An operator signal is checked against the displayed wait (its address) and revision just before it is sent, not inside the store's signal transition: a wait resolved in between leaves the message buffered for the next wait on that address (the store's signal takes no wait ID yet). No dependency graph in Compare. The run view's graph is drawn from the recorded dependencies of §19.8; a run without them shows the order of reach and says so. No workflow byte sizes on SQLite or Redis. The dashboard body limit stays 64 KiB, below the API's 272 KiB for start, edit-and-rerun and supply-result.

## 19. Telemetry and operations (B7)

The names, units, attributes, buckets and event IDs are frozen in 18 (§2.1 spans, §3.1 instruments, §5 logs 1801–1806, §9 alerts); this section says when each is emitted and what the stores keep.

### 19.1 Metrics

- Emitted by the engine after the store call returns (after commit), outside every lock and store transaction; a listener that throws or blocks never changes a decision (18 §3.4). A replayed start, signal or command is not counted again; a commit whose outcome is unknown counts `runwick.workflow.settlement{unresolved}` and nothing else.
- `runwick.workflow.name` is a registered workflow name or `_other`. `runwick.workflow.step` is the step's code name for the first 256 distinct well-formed names in the process, then `_other`. Run, wait, step, business and attribute values never become labels.
- `started` counts a run when its creating transaction commits (client, management, start intent, child, continuation, fork, edit and rerun); `ended` and `duration` count the activation that committed the terminal state; `resumed` and `wake.delay` count each fresh claim (a retake by the same activation job is not counted); `wait.duration` is recorded once per resolved or timed-out wait, by the claim whose eligibility that resolution caused (wait members are not counted separately).

### 19.2 Application-wide gauges

The application collector (18 §4) samples `IWorkflowStore.SampleAsync` within its 1 s budget, only when workflows are registered. The sample holds runs per (queue, active state) up to 10,000, the oldest `updated_at` of `ready` and `needs_attention` runs per queue, and per queue the `waiting` runs with an open wait due more than 60 s before the snapshot. PostgreSQL and SQLite read them through partial indexes (`wf_runs_active_ix`, `wf_waits_due_ix` and their SQLite twins); Redis reads its indexes (§19.7). Stale snapshots report nothing (absent, not zero). A queue with overdue waits logs 1802 once per sample (rate limited). A waiting run is never "late" by itself: a week-long sleep shows only in `runwick.workflow.runs{state=waiting}`.

### 19.3 Spans and trace context

A new run stores the W3C `traceparent` of the span that started it (`trace_parent`; Redis: the run doc). Each activation gets a short `runwick.workflow.activation` span under the activation job's `process` span, **linked** to that stored context (an unparsable value is ignored). Step tries, checkpoints, signals, starts and claims are short spans (18 §2.1). No span stays open across a wait; no baggage is read or written.

### 19.4 Stored observations

- **Activations** (`wf_activations`; Redis `wf:<run>:v`): one row per fresh claim — sequence, eligible time (when the run became ready: the start, the wake's commit, or a timer's due time), claim time and reason (`start`/`wake`/`timer`). Their difference is the activation's queue delay. Store times only.
- **Waits** keep their creation and resolution times; **attempts** keep begin and end times. Detail retention removes all of these with the run's other records (§17.6).
- **Resource usage** per step try (`usage`, JSON) is recorded when the worker records attempt resource usage (`RecordResourceUsage`). It is the worker process's usage over the try and is labelled process-wide: it includes concurrent work and is never the step's own cost. Absent otherwise.

### 19.5 Logs

1801 replay mismatch (run parked in `needs_attention`), 1802 stalled wake (collector), 1803 lost ownership of an activation, 1804 cleanup failed, 1805 operator command refused, 1806 recovery pass repaired runs. All are rate limited per 18 §5 and carry no payloads or reasons.

### 19.6 Analysis and comparison

From stored facts only (`AnalyzeWorkflowAsync`, `CompareWorkflowsAsync`):

- Totals are interval unions: parallel steps and overlapping waits count once. Categories: active (step tries), waiting by kind (intended part, up to the due time), `overdue` (an open wait past its due time), back-off between tries, activation queue delay, and the rest.
- The critical path is walked back from the run's end: at each point the interval that ended last determined what came next. With recorded dependencies (§19.8), once the walk is on a step or wait only that operation and the ones it depended on qualify (activation queueing always does), so a sibling that merely ended later is never blamed; a run with none recorded falls back to timing alone and `Gaps` carries `dependencies_not_recorded`. At a join, two branches that ended within 1 ms of each other are reported in `Ties`, never silently picked. A readable child workflow (up to depth 3 and 50 children, within the caller's queue grants) contributes its own path in place of the parent's blocked interval, never both; a child job contributes its blocked interval. A child interval's `recordId` is the child's ID only when the caller may read it (a child run within its `Workflows.Read` queues; a child job with `Jobs.Read` on every queue), else the wait's ID, on the path, in delays and in ties.
- `Delays` ranks the path's performance delays (never intended sleeps or event waits) and is empty when the evidence is incomplete (no activation timings recorded, or time no record explains); `Gaps` says why.
- An unfinished run's analysis is `Provisional`. Comparisons use raw durations (nearest rank, never averaged percentiles), withhold percentiles below 5 completed runs per side, give no percentage against a zero baseline, report unfinished runs separately, and never claim a cause.

### 19.7 Redis run indexes

The `wf:runs` scan (and its 20,000-run limit) is gone. Every workflow script that changes a run's doc moves that run's members in these lexical sorted sets in the same script: `wf:ix:c` (all runs, newest first), `wf:ix:k:<cell>` per (name, version, queue, state, attention code) with the registry `wf:ix:cells`, `wf:ix:act` (ready and running), `wf:ix:dl` (open runs with an unlatched deadline), `wf:ix:done` (finished runs whose detail is kept), `wf:ix:since:<queue>:<state>` (ready and needs-attention runs by `updated_at`) and `wf:ix:due` (waiting runs by their earliest open due time). List reads merge the matching cells newest first in pages; counts are per-cell cardinalities; retention reads `wf:ix:done` up to the horizon; recovery reads due deadlines from `wf:ix:dl` and sweeps `wf:ix:act`; the gauges read cardinalities and first members. A filter the indexes cannot answer (open wait kind, run IDs) reads docs, bounded to 20,000 index members per call (`statement_timeout`, as SQL does).

### 19.8 Recorded dependencies

Every step, event or read wait, sleep, `any`/`all` group and child records `depends_on`: the IDs of the operations whose results the handler had been given when it made the call. The context keeps a frontier of delivered results; a delivered result replaces in it the results it depended on, so a sequence records one edge per step and a `Task.WhenAll` join records its members. A saved operation keeps the edges of its first call; on replay its result is delivered with those edges, so the frontier, and the edges of anything new, are the same as in the original run.

To make that exact, the handler runs on its own synchronization context for the invocation (`HandlerPump`): handler code and its continuations run one at a time, and each result — fresh or replayed — is handed over as a separate item, never in the middle of handler code. Calls made in one stretch of handler code (a `Select` that starts a fan-out) therefore see the same frontier however fast their bodies finish. Step bodies run off that context. Consequences for handler code: blocking on an operation (`.Result`, `.Wait()`) deadlocks the invocation, and an `await … ConfigureAwait(false)` in the handler leaves the context, so calls after it can record edges by timing; neither is supported. Group members record nothing (the group does); a parked retry's wait records the step's dependencies, which the try after the delay keeps. A result is delivered as one item that also queues the handler's continuation, so handler code resumes in delivery order before anything it queues later; a callback posted to the context that throws faults the invocation (the context keeps running), and a cancellation callback registered with `useSynchronizationContext` runs on it. Compensation runs every undo on the context. The invocation's outcome is read only after every item queued on the context before the handler returned has run, so a callback posted just before a synchronous return still faults it.

Each call records at most the 16 most recently delivered results of the frontier, so a fan-out of n steps followed by another stores at most 16 n IDs, not n². The replay check of §2.4 does not judge an operation whose list reached 16. Edges of a call made after a crash can differ from the edges the lost invocation would have recorded (the replay delivers every saved result before new code runs): edges are exact for saved operations and an over-approximation for new ones. A non-durable await between two calls (`Task.Delay`, `Task.Yield`) lets the replay check see a saved operation as skipped before the code reaches it; such awaits between effects are not supported.

Storage: `depends_on` (text, comma-separated IDs; IDs are hex, an empty string is "none") on `wf_steps` and `wf_waits` (PostgreSQL revision 34 and SQLite revision 5, edited in place, both unreleased) and a `DependsOn` list on the Redis step and wait records (layout 4). Copies for fork and supplied results keep the edges. The steps read (`ListWorkflowStepsAsync`, `GET …/workflows/{id}/steps`, `runwick workflows steps`, the step detail) adds an optional `dependsOn`: the step IDs before it, with a dependency through a wait, timer or child followed through that wait's own edges (the raw edges, waits included, are what the analysis uses). Null means the step recorded none. The dashboard graph places each step one column after the latest step it depended on; keyed steps of one name with the same dependencies share a node (a fan-out).

## 20. Test helper (`Runwick.Testing`)

### 20.1 What it is

`WorkflowHarness` runs an application's workflows in a test with no database, host or worker. Registration is the normal `AddRunwick` call with `UseWorkflowHarness()` in place of a store; the harness is resolved from the built provider. It uses the production engine unchanged: `WorkflowClient`, `WorkflowActivationHandler`, `WorkflowContext` and the control service. Only two things are simulated, and the harness says so (00 §13): the store (`MemoryWorkflowStore`, internal, which follows the PostgreSQL store's rules for claims, fences, waits, signals, groups, children, continuation, deadlines, cleanup, pause and resume, retry and supply result, with command receipts; like the stores it retires open waits when a reason latches, latches a due deadline at park, and treats a message ID as a duplicate across the continuation chain) and the clock (a `TimeProvider` that only moves when the test moves it; it starts at 2026-01-01Z). It is not a store driver and is not registered as one outside tests.

Activations, timers and child jobs run one at a time on a background pump. A child job (`RunJobAsync`) runs through its registered `IJobHandler<T>` directly, without job middleware; a `PermanentJobFailureException` or exhausted executions answer the parent with `workflow_child_failed`. An activation that faults is retried at once up to the activation job's `MaxExecutions`.

### 20.2 API

| Member | Behaviour |
| --- | --- |
| `StartAsync(input, options?)` | Starts a run through the client. |
| `FakeStep<T>(stepName, key => result)` | Replaces the body of every step with that name (all forms: `StepAsync`, typed, `TryStepAsync`; a fake for a `TryStepAsync` may return a `StepResult<T>`), in the handler and in its cleanup. The result is saved and replayed like a real one. |
| `CrashAfter(stepName)` | Armed before the start. The first activation that saves that step is abandoned right after the save (its attempt is fenced out and its token cancelled); a fresh activation retakes the run. One shot. |
| `WaitUntilWaitingAsync(run, waitName)` | Returns once the run is parked on an open wait of that name (event, read, sleep, group or child). Throws with the run's state and open waits if the run reaches a state where that can no longer happen. |
| `SendEventAsync(run, event, payload, messageId?, correlationId?)` | `IWorkflowClient.SignalAsync`. |
| `AdvanceTimeAsync(by)` | Moves the clock in steps to each due timer up to the target and runs what falls due: sleeps, wait time-outs, parked retries and run deadlines, including the deadline of a handler still running (its watcher latches it). |
| `ResultAsync<T>(run)` | Runs until the run, followed through continue-as-new, is terminal (or idle in `needs_attention`, which throws) and returns the outcome. |
| `Steps(run)` | Names of the run's steps, waits and children in recorded order. |
| `PauseAsync`, `ResumeAsync`, `CancelAsync`, `RetryStepAsync(run, stepName, key?)`, `SupplyResultAsync<T>(run, stepName, value, key?)` | The `IWorkflowControl` commands with a fresh command ID and the current revision; a refusal throws `WorkflowException` with the store's code. |
| `Client`, `Now` | The registered `IWorkflowClient` and the harness clock. |

### 20.3 Proof against the real stores

`tests/Runwick.Core.Tests/WorkflowHarnessTests.cs` runs the proposal's testing example and the shared workflow bodies of `tests/Runwick.Harness/Workflows` on the harness, with the same case traits: WF-FIRST-PROOF, WF-SUSPEND, WF-FENCE, WF-SIGNAL-RACE, WF-TIMER, WF-MISMATCH, WF03, WF04, WF36, WF37, WF38, WF08, WF08-DEADLINE, WF09, WF10-PATCH, WF10-CONTINUE, WF35 and WF-B3-RETRY. Stored-state checks read the in-memory store's run read model instead of SQL or the Redis probe; waits on real time become clock moves.

Not run in memory, and why:

- WF10 (version capability filter): needs workers with different registrations reserving activations; the harness has one registry.
- WF-RECOVERY: needs lost jobs and the recovery pass; the harness has no job queue to lose them from (`RepairAsync` returns 0).
- WF-B3-RERUN, WF32 and WF33 (rerun, fork, edit and rerun), WF34 (compensation), bulk, WF44 (attribute search): store-only commands and queries the simulated store does not implement; they throw `workflows_unsupported`.
- WF-MGMT-01…04 and WF-TEL-01/02: management sessions, HTTP routes, retention and telemetry on a running host.
- Caller-transaction starts and the worker-slot part of WF-FIRST-PROOF: they are about the real store and worker.

### 20.4 Limits

- Short in-activation retry delays (a step retried within the activation) use real `Task.Delay`; parked retries use the harness clock.
- One activation at a time, so tests of several workers racing for a run belong on a real store.
- The simulated store keeps everything in memory for the life of the provider and has no retention.
