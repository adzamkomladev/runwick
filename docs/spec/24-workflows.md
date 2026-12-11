# 24 — Durable workflows

**Sources:** docs/plans/durable-workflows-plan.md (decisions 1–13, 7 and 11 December 2026), docs/plans/durable-workflows-test-plan.md, docs/proposals/durable-workflows.md, docs/proposals/durable-workflows-syntax.md, docs/reports/prior-art-durable-workflows.md, docs/reports/prior-art-wolverine-workflows.md.

## Changes

- 2026-12-11 (B0): chapter created. It records the B0 decisions the plan asked for (§2) and the contracts and PostgreSQL storage for the first vertical slice (B1, B2). Later milestones add their sections here and in the chapters they touch. Nothing in this chapter changes the behaviour of ordinary jobs.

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

The run row is locked (`SELECT … FOR UPDATE` on PostgreSQL, the single writer on SQLite) by park and by signal, so they serialize: a signal either sees the run `running` (message only stored; the parker finds it before parking and continues in the same activation) or `waiting` (it wakes the run). A notification is never needed for correctness.

Timer decision (plan "Two options for B0", option 1): **timers are delayed activation jobs.** No second scanner. An early event wakes the run with a new activation; the delayed job later runs, sees its wait closed and finishes as a no-op. The cost is one stale job per wait with a deadline that ends early; WF22 measures it. The due-wait index stays available as the fallback if a million-parked-run measurement shows the job table suffers.

Redis has no caller transaction. Its park, signal and complete are single Lua scripts (B4).

### 2.3 Ownership fence

Each activation job carries `(runId, activationSeq)`. When it starts, the engine **claims** the run: `UPDATE … SET owner_attempt = @attemptId WHERE run_id = @run AND activation_seq = @seq AND state IN ('ready','running')`. Every later write of that activation (step save, park, complete) includes `owner_attempt = @attemptId` in its condition. A later attempt of the same activation job (after lease loss) takes ownership, and every write of the old attempt is rejected (`workflow_ownership_lost`). The activation's own staged completion is still checked by the job lease, so a stale attempt can never finish the job either.

### 2.4 Replay identity and limits (item 3)

- A step's identity is `(kind, name, key, occurrence)`. `occurrence` counts earlier calls with the same `(kind, name, key)` in this invocation, in call order. Keyed fan-out uses `key` and is therefore independent of completion order.
- Each saved step stores a **digest**: SHA-256 over the canonical encoding of kind, name, key, occurrence, result contract type name and, for reusable steps, the serialized input. On replay a different digest stops the run in `needs_attention` with code `workflow_replay_mismatch` before any new effect.
- Limits (spec 06 values, first cut, to be calibrated by WF22): input 256 KiB, step result 256 KiB, signal payload 64 KiB, steps per run 10,000, parallel step bodies per activation 32, attributes per run 16 (name 64 bytes, value 256 bytes). Going over a limit is an error at the call; durable values are never truncated.

### 2.5 Step attempt records (decision 12)

Every try of a step is one immutable attempt row, written in the **same store call** as the step result after the try ends. Nothing is written when a try starts (except for compensatable steps, B3). A retried step writes one attempt row per try and its result row on the final try.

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

`StepResult<T>` (`Succeeded`, `Failed(code, message)`, `Retry(reason, delay)`), `StepOutcome<T>` (`Value` or `Error`), `EventOutcome<T>` (`TimedOut`, `Value`), `WorkflowOutcome<T>` (`Status` ∈ `Completed`, `Failed`, `Cancelled`, `TimedOut`, plus `Value` or `Error`) are records. Step failures never reach workflow code as exceptions.

Registration: `builder.AddWorkflow<TInput, THandler>()`. A run is pinned to `(name, version)` at start. A worker claims an activation only for a version it registered; otherwise the activation fails with `workflow_version_unsupported` and the run stays `ready` for a capable worker (B3 adds the capability filter).

## 4. Run states

`ready` → `running` → (`waiting` | `ready` | `completed` | `failed` | `needs_attention`). `cancelled` and `timed_out` arrive in B3.

- A `StepAsync` whose step returns `Failed`, or exhausts its retries, parks the run in `needs_attention` with the step's code. `TryStepAsync` returns the failure to the handler instead.
- A handler that throws is an orchestration fault: the activation job is retried under its own job retry policy; on exhaustion the run is `failed` with code `workflow_handler_failed`.
- `StepResult.Retry(reason, delay)` and thrown exceptions inside a step body are retried up to the step's attempt budget (default 3). A retry with a delay of 1 s or more parks the run with a timer activation; a shorter delay retries inside the same activation.

## 5. PostgreSQL storage (B2, schema revision 34)

Migration `0002_workflows` adds tables only. No job data is rewritten, so a revision-33 store upgrades in place (decision 8). No foreign keys (v0.3.0 rule); each command checks its links.

| Table | Key | Purpose |
|---|---|---|
| `wf_runs` | `run_id` | application, name, version, queue, business_id, state, revision, activation_seq, owner_attempt, input, result, error_code, error_message, created_at, updated_at, completed_at |
| `wf_bindings` | `(application, name, business_id)` | start deduplication; holds run_id and the input digest |
| `wf_steps` | `(run_id, step_id)` | step_id = hex of identity digest; kind, name, key, occurrence, digest, state, result, error_code, attempts, created_at, completed_at |
| `wf_step_attempts` | `(run_id, step_id, attempt)` | started_at, ended_at, outcome, error_code |
| `wf_waits` | `(run_id, wait_id)` | kind (`event`, `sleep`, `retry`), event_name, due_at, state (`open`, `resolved`, `timed_out`), message_id |
| `wf_inbox` | `(run_id, seq)` unique `(run_id, message_id)` | event_name, payload, accepted_at, consumed_by_wait |
| `wf_attributes` | `(run_id, name)` index `(name, value)` | run attributes |

Indexes: `wf_runs (application, state, created_at)`, `wf_inbox (run_id, event_name, seq) WHERE consumed_by_wait IS NULL`.

## 6. Tests required at B2

WF03–WF07 parts that apply to PostgreSQL, plus:

- **First proof.** Start an order workflow; step `charge` saves; the worker is killed after the save; another worker resumes and does not run `charge` again; the run parks on `approval`; with one execution slot an unrelated job finishes during the wait; a signal resumes the run; it completes; the stored history explains every step.
- **Suspension cases.** `catch (Exception)` around a wait, `try/finally` around a wait, a parallel `Task.WhenAll` where one branch waits while two step bodies run, an event that arrived before the wait (synchronous completion), a delayed event.
- **Fence.** A stale attempt's step save and park are rejected after another attempt claimed the run.
- **Signal race.** A signal committed while the run is `running` is consumed by the next wait in the same activation; a signal while `waiting` creates exactly one activation; a duplicate message ID is reported `duplicate` and creates nothing.
- **Timer.** A wait with a timeout that times out; an early event followed by the stale timer job finishing as a no-op.
- **Mismatch.** Changing a step name between activations parks in `needs_attention` with `workflow_replay_mismatch`.
