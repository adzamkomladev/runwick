# 24 — Durable workflows

**Sources:** docs/plans/durable-workflows-plan.md (decisions 1–13, 7 and 11 December 2026), docs/plans/durable-workflows-test-plan.md, docs/proposals/durable-workflows.md, docs/proposals/durable-workflows-syntax.md, docs/reports/prior-art-durable-workflows.md, docs/reports/prior-art-wolverine-workflows.md.

## Changes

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

A worker without the run's `(name, version)` throws `workflow_version_unsupported` before the claim commits, so the run keeps its state. A later attempt of the same activation job (after lease loss) takes ownership, and every write of the old attempt is rejected (`workflow_ownership_lost`). The activation's own staged completion is still checked by the job lease, so a stale attempt can never finish the job either.

### 2.4 Replay identity and limits (item 3)

- A step's identity is `(kind, name, key, occurrence)`. `occurrence` counts earlier calls with the same `(kind, name, key)` in this invocation, in call order. Keyed fan-out uses `key` and is therefore independent of completion order.
- Each saved step stores a **digest**: SHA-256 over the canonical encoding of kind, name, key, occurrence, result contract type name and, for reusable steps, the serialized input. On replay a different digest stops the run in `needs_attention` with code `workflow_replay_mismatch` before any new effect.
- Limits (spec 06 values, first cut, to be calibrated by WF22): input 256 KiB, step result 256 KiB, signal payload 64 KiB, steps per run 10,000, parallel step bodies per activation 32, attributes per run 16 (name 64 bytes, value 256 bytes). Going over a limit is an error at the call; durable values are never truncated.

### 2.5 Step attempt records (decision 12)

Every try of a step is one immutable attempt row, written in the **same store call** as the step result after the try ends. Nothing is written when a try starts (except for compensatable steps, B3). A retried step writes one attempt row per try and its result row on the final try. A retry that parks (delay of 1 s or more) has no result yet: its tries are saved in one fenced call just before the park, and the next try continues the numbering.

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

Client shapes: `WorkflowStartOptions { BusinessId }` (a run ID when null); `WorkflowStart(RunId, Created)` (`Created` is false when an identical earlier start made the run; a different input under the same business ID throws `workflow_start_conflict`); `SignalReceipt(RunId, MessageId, Disposition)` with `Accepted`, `Duplicate` (same message ID, whatever the body) or `RunClosed` (terminal run, nothing stored); a signal to an unknown run throws `workflow_not_found`. `WorkflowStatus` carries name, version, business ID, state, error and times. Refusals are `WorkflowException(Code)`. `WaitForResultAsync` polls until `completed` or `failed`.

A store without workflows (SQLite and Redis until B4) refuses `AddWorkflow` at start-up with `workflows_unsupported`.

Registration: `builder.AddWorkflow<TInput, THandler>()`. A run is pinned to `(name, version)` at start. A worker reserves an activation only for a version it registered (§10); the claim's `workflow_version_unsupported` check stays as a second line.

B3 adds to `IWorkflowContext`: `WaitForEventAsync(eventName, timeout, correlationId)`, `WaitForAnyAsync`, `WaitForAllAsync`, `ReadEventAsync` (§7), `RunJobAsync`, `TryRunJobAsync`, `RunWorkflowAsync`, `TryRunWorkflowAsync`, `ContinueAsNewAsync` (§9) and `Patched` (§10); to `IWorkflowClient`: `CancelAsync` and the optional `correlationId` of `SignalAsync`; `[WorkflowTimeout]`, `WorkflowStartOptions.Timeout` and `IWorkflowCleanup<TInput>.OnAbandonedAsync(input, wf, AbandonReason, ct)` (§8); `EventSpec`, `EventMatch`, `EventMatches`; `SignalDisposition.Retired`; `WorkflowStatus.CleanupState` and `SuccessorRunId`. `TryRunJobAsync` returns `StepOutcome<bool>` (`Value` true on success). `WaitForResultAsync` returns `Cancelled` and `TimedOut` outcomes and follows a continuation chain.

## 4. Run states

`ready` → `running` → (`waiting` | `ready` | `completed` | `failed` | `needs_attention` | `cancelled` | `timed_out` | `continued`). The last five, with `completed`, are terminal; `needs_attention` is not (a deadline or a cancellation still ends it, §8).

- A `StepAsync` whose step returns `Failed`, or exhausts its retries, parks the run in `needs_attention` with the step's code. `TryStepAsync` returns the failure to the handler instead.
- A handler that throws is an orchestration fault: the activation job is retried under its own job retry policy; on exhaustion the run is `failed` with code `workflow_handler_failed`.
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

Indexes: primary keys and `wf_inbox (run_id, message_id)` unique only. Every B2 query reads one run by `run_id`, so no plan guard is needed (PLAN-04 lists `wf_inbox` as keyed by run). The list indexes `wf_runs (application, state, created_at)` and `wf_attributes (name, value)` arrive with the management reads in B5, together with their plan-guard entries.

`ordinal` is the step's position among the step calls of an invocation. A new step whose position is already held by a saved step of another identity is a replay mismatch (`workflow_replay_mismatch`), which is how a renamed step is caught; the digest catches a changed result type at the same identity. Wait IDs use the same identity digest with kind `event` (name = event name), `sleep`, or `retry` (name = step ID, occurrence = the try number).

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
- **Waking.** Latching a reason on a `waiting` or `needs_attention` run makes it `ready` with a new activation; a `ready` run keeps its queued activation. A `running` owner finds the reason itself: while the handler runs, the activation polls the store every second and at the deadline (latching `timed_out` when due). It then sets the latch, cancels the handler's `CancellationToken`, lets step bodies that are already running finish and saves them (a body that ignores cancellation keeps the slot until it ends), and runs the cleanup in the same activation. A park, a finish or a continuation that finds a latched reason does not happen; the activation reloads and runs the cleanup. A late successful result therefore never replaces the reason.
- **Cleanup.** An activation that claims a run with a reason calls `OnAbandonedAsync` when the handler implements `IWorkflowCleanup<TInput>`. Its steps (kind `cleanup`) and waits have identities of their own, are checkpointed like any step and replay after a crash, so the logical cleanup happens once. It may park (a retry, a sleep). It runs under its own budget: step attempt budgets as usual, and the activation job's executions for orchestration faults.
- **Outcome.** The run ends `cancelled` (`workflow_cancelled`) or `timed_out` (`workflow_timed_out`). `cleanup_state` is `completed`, `failed` (with `cleanup_error`, e.g. an exhausted cleanup step) or null when there is no cleanup. `WaitForResultAsync` returns `Cancelled` or `TimedOut` with that code; the message notes a failed cleanup.

## 9. Children and continuation (B3)

- **Child job.** `RunJobAsync(name, job)` is a wait of kind `job`. The park that first registers it stages the job with the store's caller-transaction dispatch, saves its ID on the wait and writes a `wf_child_jobs` row, all in the park transaction, so there is exactly one child per wait and the parent holds no slot while it runs. The recovery pass (§11) finds child jobs that reached `succeeded`, `failed` or `cancelled`, deletes the link row and answers the wait in one transaction, waking the parent if it is parked. A failed or cancelled child answers `workflow_child_failed`. `RunJobAsync` parks such a failure in `needs_attention`; `TryRunJobAsync` returns it.
- **Child workflow.** `RunWorkflowAsync(name, input)` is a wait of kind `workflow`. The park creates the child run (pinned to the newest registered version, business ID `<parent run ID>/<wait ID>`, `parent_run_id` and `parent_wait_id` set) with its first activation in the same transaction. The child's terminal finish answers the parent's wait (result bytes, or the child's error code) and wakes the parent in the child's finishing transaction (locks: child, then parent). `needs_attention` is not terminal, so the parent keeps waiting.
- **Children are independent.** Cancelling or timing out a parent does not cancel its children. A child that finishes after its parent ended only closes the wait.
- **Continuation.** `ContinueAsNewAsync(next)` latches; the activation then, in one transaction: creates the successor (same workflow name, newest version, same business ID, `predecessor_run_id`, parent link copied, `chain_depth` + 1, its own deadline from the definition), moves the business binding, copies the attributes, moves unconsumed inbox messages once in their order (keeping message IDs and acceptance times; the old rows are marked `continued`), and ends the old run `continued` with `successor_run_id`. A chain has at most 10,000 runs (`workflow_limit_exceeded` at the call). Signals to the old run ID answer `RunClosed`. `WaitForResultAsync` follows the chain.

## 10. Versions and patches (B3)

- **Capability filter.** The activation job's payload version is the **capability number** of the run's `(name, version)`: 1 + (the first 4 bytes of a domain-separated canonical digest of name and version, mod 2³¹ − 2). The activation job type has one decode route per registered workflow version, so a worker advertises exactly those numbers and the store's existing reservation filter never gives it an activation of another version. The run stays `ready` with a pending activation job, visible in the job lists, until a worker with that version runs. Two registered versions with the same number are refused at registration (`invalid_workflow`). A collision with a version the worker did not register is still stopped by the claim (`workflow_version_unsupported`).
- **Patches.** `wf.Patched(changeId)` returns a recorded decision. The first call in a run decides: true when the run has no saved history beyond this point (nothing saved that this invocation has not yet replayed), false otherwise. The decision is saved as a step row of kind `patch` (result `true` or `false`) before any later effect of the invocation is saved, and later calls return it.

## 11. Recovery pass (B3)

Each worker of an application with workflows runs one bounded pass about every second (not while draining). Every repair runs in its own transaction and rechecks under the run lock, so several workers can run it without a leader.

1. Up to 100 finished or missing child jobs from `wf_child_jobs` are delivered (§9).
2. One page of 100 runs in run-ID order is checked; the cursor moves on each pass and restarts after the last page. A run whose deadline is due with no reason latched gets `timed_out` (§8). A `ready` run whose current activation job (`activation_job`) or a `running` run whose owner job is finished or gone gets a new activation with the next activation sequence.

After a successful repair the next full pass finds nothing to do.

## 12. Tests and deviations (B3 part 1)

`tests/Runwick.Postgres.Tests/WorkflowLifecycleTests.cs` covers WF36 (any-group winner by acceptance order with early signals, retired losers, one continuation, explicit timeout), WF37 (all-group partial progress across a worker restart without a wake, duplicate and retired deliveries, timeout with partial matches, invalid groups, changed membership on replay), WF38 (FIFO reads, a timed-out read that consumes nothing, correlated replies and retirement), WF08 (cancel of a parked run with a checkpointed cleanup, cancel of a running body that ignores cancellation, exhausted cleanup, a deadline that fires after cancellation; deadlines on a parked, a running and a needs-attention run), WF09 (child jobs and workflows at one execution slot, failures through the `Try` forms, three children in a `Task.WhenAll`), WF10 (capability filter, patch decisions, a three-run continuation chain) and the recovery pass.

Deviations and limits, to revisit:

- Children started inside one `Task.WhenAll` are created one per activation: the first child's park latches the invocation, so the later calls start nothing (24 §2.1). They still run without holding a slot.
- The FIFO cursor is the per-message consumption link, not a separate per-stream number.
- Child job outcomes are delivered by the recovery pass, so a parent wakes up to about a second after its child job ends. Child workflows wake their parent at once.
- The running-owner poll (1 s), the recovery interval (1 s) and page size (100) are fixed.
- WF12 (caller-transaction starts and steps) and the operator controls are not in this part. Killing a worker during cleanup is covered only by the general retake rule (§2.3), not by its own test.
