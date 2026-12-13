# Round 3 engine review

**Verdict — No. Hold the base before P0–P3.**

Reviewed `779498f9` → `7b85e410` against `docs/spec/24-workflows.md`, including the engine-facing provider implementations.

| Previous `final-engine.md` findings | Count |
|---|---:|
| Fixed | 8 |
| Partial | 5 |
| Missing | 0 |

All **71 existing suspension and harness test cases passed** in an in-memory .NET 10 compilation. Additional probes reproduced five correctness defects that warrant holding the base.

File references are relative to `src/Runwick/Workflows/` unless another project is named. Confidence is high unless stated otherwise.

## Blocking findings

### 1. High — A removed approval still permits a new effect

**Previous finding 6 — Partial.**

`WorkflowContext.cs:189–206,586–606`  
Spec 24 §2.4, line 91.

The 17-entry encoding correctly distinguishes a complete list of 16 dependencies from a cut list. The admission check still has a hole.

`Overdue()` checks whether every recorded dependency was delivered **before** checking whether the dependency list was cut. When a prerequisite is still being fetched, the approval is ignored and admission never waits for the outstanding replay.

I recorded a parallel join followed by an approval. Replacement code started the saved steps and shipping together, with the saved reads deliberately held back.

| Join width | Recorded dependencies | Shipping calls before reads finished | Final outcome |
|---:|---:|---:|---|
| 1 | 1 | 1 | `NeedsAttention` |
| 16 | 16 | 1 | `NeedsAttention` |
| 17 | 17 | 1 | `NeedsAttention` |
| 40 | 17 | 1 | `NeedsAttention` |

Shipping was checkpointed in every case. The mismatch arrived too late.

The existing test at `tests/Runwick.Core.Tests/WorkflowSuspensionTests.cs:1055–1095` awaits the entire join before attempting shipping.

**Smallest fix:** Treat dependency checks affected by outstanding replay reads as undecided. Wait for those reads and their delivery continuations, then repeat admission. Preserve the unchanged asymmetric parallel-branch test.

### 2. High — The drain can still lose a nested callback's step

**Previous finding 9 — Partial. New defect in the counter-based drain.**

`WorkflowContext.cs:262–275`  
`HandlerPump.cs:18–36,111–127`

`Executed` counts callbacks when they start. It does not establish that the currently executing callback has finished posting other work.

1. Callback A is running when the drain samples `Executed`.
2. The drain queues its barrier.
3. A queues callback B behind the barrier.
4. The barrier runs and resumes the drain before B starts.
5. The counter has advanced by exactly one, so the drain closes admission.

I reproduced this with a controlled interleaving using the actual pump.

| Probe | Observed |
|---|---|
| Nested callback throws | 3 missed faults in 172 attempts |
| Nested callback starts a fresh step | 2 `Completed` outcomes without a checkpoint in 113 attempts |
| Nested callback starts a missing-value read | 2 `NeedsAttention` outcomes instead of the store fault in 32 attempts |

These are stress-probe observations, not estimates of production failure rates.

**Smallest fix:** Decide quiescence and close admission on the single-reader pump itself, with an atomic accounting of accepted and finished work. Repeat when callbacks have queued more work. Checking `Queued` separately would still leave a race between its decrement and the `Executed` increment.

### 3. High — A wait-bound signal can reach a later wait

**Previous atomic-binding deferral — Partial.**

`src/Runwick.Testing/MemoryWorkflowStore.cs:668–695`  
`WorkflowContext.cs:1092–1094`  
`IWorkflowStore.cs:275–283`

The same early return exists in:

- `PgWorkflowStore.cs:823–858`
- `SqliteWorkflowStore.cs:825–853`
- `RedisWorkflowStore.cs:1230–1249`

The store validates the named wait, but a `ready` or `running` run receives an ordinary inbox message without a persistent wait binding.

I reproduced the complete sequence using `MemoryWorkflowStore` and the real handler context.

1. A handler parks with an event wait and a sibling retry.
2. The retry timer claims the run. The event remains open.
3. Two different message IDs target that same wait at revision 5.
4. Both signals return `Accepted`.
5. The running invocation detects the inbox and reloads.
6. Two consecutive event waits consume the two messages.

The final result was `Completed`, with `msg1` followed by `msg2`. Both messages had been explicitly addressed to the first wait.

This violates §17.4's guarantee that the named wait is the one the message resolves.

**Smallest fix:** Atomically reserve the named wait and associate its message with that wait, including while the run is ready or running. Reject a competing binding as `stale_wait`. Alternatively, refuse bound delivery in states where that guarantee cannot be honored.

The memory implementation should also sample `Now` once for validation, insertion and delivery. Its current separate clock reads can straddle the timeout.

### 4. High — An undo marker can precede its refund

**Earlier re-engine finding 14 — Partial in the adjacent callback case.**

`WorkflowContext.cs:1491–1535`  
Spec 24 §13.6, line 275.

The ordinary unawaited-refund test passes. However, `UndoAsync` still calls only `DrainBodiesAsync()` before saving `undone`.

An undo callback posts another callback that starts the refund step, then returns immediately. The body drain sees no registered work and writes the marker.

My probe completed with the following checkpoint order:

```text
undone
undo
```

A crash between those writes permanently skips the refund on replay because the target already has its marker.

**Smallest fix:** Use the corrected pump-and-operation drain before each undo marker, without permanently closing admission between compensation targets. Keep the current target scope until that drain finishes.

### 5. High — A renamed cleanup retry escapes replay validation

**Previous finding 8 — Partial.**

`WorkflowContext.cs:110–118,517–518`  
`WorkflowActivationHandler.cs:137–145`  
Spec 24 §§2.4 and 8.

The ordinary handler now recognizes a timer-resolved retry. Cleanup and compensation contexts exclude wait history entirely.

I reproduced this sequence:

1. A cleanup step requests a five-second retry and parks.
2. Its timer resolves the retry.
3. Replacement cleanup code calls a differently named step.
4. The replacement body executes and cleanup completes.

Observed result was `Park → Completed`, with one replacement body call.

The original unfinished operation has attempt history but no final step row, so nothing checks its identity.

**Smallest fix:** Record which phase and, where applicable, compensation target owns a retry. Include the latest matching retry in replay validation for that scope.

## Standards and known gaps

These can be tracked through Sol's adversarial pass and the soak, independently of the blockers above.

### Medium — History metrics can run under the context lock

`WorkflowContext.cs:730–746,797–824`  
`src/Runwick/Telemetry/Telemetry.cs:423–438`

A synchronous store read can finish before `Read()` returns to its caller inside `_lock`. The history listener consequently runs while the context lock is held, contrary to §19.1.

I verified that both history instruments ran with `Lock.IsHeldByCurrentThread == true`. A blocking listener waiting on another context operation can deadlock the invocation.

**Smallest fix:** Reserve the shared read task under the lock, then perform the store call and publish measurements outside it.

### Medium — Missing scalar values are measured as successful reads

**Previous finding 4 — Partial.**

`WorkflowContext.cs:742,770–774,813–825,1278`

A missing step result returned by the store produced:

```text
history.read.size       result=ok
history.read.duration   result=ok
Invocation              Faulted
```

Scalar reads pass an empty required-ID collection into `Read()`. Their missing-value check happens after success telemetry. Group reads validate before recording success.

**Smallest fix:** Validate the requested value before publishing success, including requested values that share a speculative read.

### Low — Deferred-read handling remains partly duplicated

**Previous finding 5 — Partial.**

`WorkflowContext.cs:690–695,1157–1162,1459–1468,1508–1518`

The common `Read()` and `Handover()` helpers improve consistency. The scalar validation and handover patterns remain repeated, contributing to the telemetry discrepancy above.

**Smallest fix:** Centralize checked scalar-value delivery and validation.

### Medium — Redis expiry counts can still be attributed to the wrong day

`src/Runwick.Redis/Lua/ops/cleanup.lua:249–266`

The common single-midnight case is fixed. The script combines every earlier day's outstanding counts into one `earlier` value and assigns it to `p.day`. When there is no previous progress day, it assigns those counts to today.

For example, outstanding Monday and Tuesday expiries recovered on Wednesday can both enter Monday's summary.

**Smallest fix:** Consume pending counts grouped by their encoded UTC day and emit the corresponding daily summaries.

**Confidence:** High from source inspection. I did not run Redis integration tests.

## Disposition of all 13 previous findings

| # | Severity | Status | Evidence |
|---|---|---|---|
| 1 | High | **Fixed** | `WorkflowContext.cs:727–790,797–811`. Four concurrent reads, shared reservations, consumed-value tracking and a 4 MiB speculative cache limit. |
| 2 | High | **Fixed** | `WorkflowContext.cs:340–355,634–665`. A delayed missing-value read now faults before the sibling park settles. The separate nested-callback race remains. |
| 3 | Medium | **Fixed** | `MemoryWorkflowStore.cs:239–242,429`; PostgreSQL `383–405`; SQLite `393–417`; Redis `wf_read.lua:49–52`. Dead or expired attempts lose deferred-read access. |
| 4 | Medium | **Partial** | Deferred reads emit metrics, but missing scalar values report success. |
| 5 | Low | **Partial** | Shared helpers exist. Scalar validation and delivery remain duplicated. |
| 6 | High | **Partial** | Complete and cut joins work after awaited replay. Outstanding prerequisites still permit new effects. |
| 7 | High | **Fixed** | `WorkflowContext.cs:859–865,905–919`; `MemoryWorkflowStore.cs:487–499`. Abandonment during the pending save retires the newly created target under the fence. |
| 8 | High | **Partial** | `WorkflowContext.cs:110–118`. Normal resolved retries are checked. Cleanup retries escape validation. |
| 9 | High | **Partial** | `WorkflowContext.cs:262–275`. Direct posted steps drain correctly. Nested callbacks can escape. |
| 10 | Medium | **Fixed** | `MemoryWorkflowStore.cs:387–419`; PostgreSQL `325–354`; SQLite `339`; Redis `783–799`. Paused timer identities survive until resume. |
| 11 | High | **Fixed** | `SqliteWorkflowStore.Steps.cs:41–44`. Checkpoint serialization precedes sampling the lease clock. |
| 12 | High | **Fixed** | `RedisWorkflowStore.Management.cs:835–905`. Purge follows empty scan pages through cursor zero and checks every record hash before unmarking. |
| 13 | Medium | **Fixed** | `RedisWorkflowStore.Management.cs:769`. The attributes hash is excluded from detail purge. |

No additional correction is needed for the original sequences marked fixed.

The earlier rejection of enforcing serial order between saved, identity-matched results remains sound under §2.4.

## Earlier re-engine findings

For completeness, the 21 findings carried forward in `final-engine.md` have the following disposition.

| Earlier IDs | Status | Assessment |
|---|---|---|
| 1–8 | Fixed | Commit verification, fault precedence, lease timing, bounded serialization, fork identity, read bounds and paused timer reporting hold. |
| 9 | Fixed | The unchanged asymmetric parallel-branch replay test passes. |
| 10 | Partial | Removed approval with outstanding prerequisite reads. |
| 11–13 | Fixed | Pending retirement, compensated pending identities and pending-before-cut refusal hold. |
| 14–15 | Partial | Posted undo work and cleanup retry identity remain unsafe. |
| 16–17 | Fixed | Group contract digests and newest-version result checks hold. |
| 18 | Partial | Immediate throwing callbacks work. Nested callbacks can escape settlement. |
| 19 | Partial, deferred | Crash-time dependency approximation remains documented in §19.8. |
| 20–21 | Fixed | Harness abandonment, deadline parking and continuation-chain duplicate handling hold. |

The strengthened caller-transaction verification also checks ownership before accepting a successful checkpoint in `PgWorkflowStore.Steps.cs:120–129` and `SqliteWorkflowStore.Steps.cs:113–118`.

## Remaining intentional deferrals

| Item | Severity | Assessment and smallest fix |
|---|---|---|
| Dependency edges after a crash | Medium | **Partial.** `WorkflowContext.cs:157–180`. A replayed sibling can add incidental edges. Track observations per continuation before treating these edges as authoritative. |
| Frontier scanning CPU | Medium | **Missing.** `WorkflowContext.cs:165–172,192–205,785–790`. Wide fan-out still repeatedly scans growing collections. Index membership and measure maximum fan-out during soak. |
| Unconsumed inbox size | Medium | **Missing.** `MemoryWorkflowStore.cs:275–278`. A large backlog still enlarges claims. Measure backlog pressure and consider bounded inbox retrieval. |
| SQLite revision-4 job seed | Medium | **Missing.** `SqliteWorkflowTests.cs:396–430`. Seed an actual pending job before migration and verify its survival. |
| Released-binary rehearsal | Medium | **Missing.** `MigrationTests.cs:217–232`. Run a released producer and reader against the upgrade sequence. |
| Broad Redis interruption coverage | Medium | **Partial.** `RedisWorkflowTests.cs:571–622,751–797`. Extend interruption tests across park, continuation, settlement and purge publication. |
| Atomic signal binding | High | **Partial and blocking.** See blocking finding 3. |

The `detail_expired` store refusals, Redis length-framed `Lex` bounds and PostgreSQL repeatable-read management pages appear correct in the reviewed paths. The Redis day-accounting exception is described above.

## Verification

- 41 suspension cases passed.
- 30 workflow harness cases passed.
- Additional in-memory probes reproduced the approval bypass, callback race, premature undo marker, cleanup retry omission, signal leakage and telemetry discrepancies.
- Provider findings are based on source inspection. I did not execute the PostgreSQL, SQLite or Redis integration suites.
- The scoped `git diff --check` passed. The full diff has trailing whitespace in a generated dashboard asset outside this review area.
- The working tree remained clean. No files were edited.

**Final recommendation — Hold P0–P3 until the five blocking findings are corrected.** The remaining diagnostic, performance, telemetry and compatibility gaps can be tracked through the adversarial pass and 24-hour soak.