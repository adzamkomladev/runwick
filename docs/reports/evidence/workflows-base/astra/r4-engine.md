# Round 4 engine review

**Verdict — No. Hold P0–P3.** Three reproducible correctness defects remain. Shipping can execute before a replay mismatch, the new drain can lose a follow-up step, and compensation can record a refund as finished without executing it.

Reviewed `7b85e410` → `04325205`. All **75 existing suspension and harness cases passed** in an in-memory .NET 10 compilation. Additional probes exposed the defects below.

File references are relative to `src/Runwick/Workflows/` unless another project is named. Confidence is high unless stated otherwise.

## Round 3 blocker disposition

| # | Severity | Finding | Status |
|---|---|---|---|
| 1 | High | Removed approval permits a new effect | **Partial.** Delayed reads are handled, but synchronous replay still permits shipping. |
| 2 | High | Nested callbacks escape the drain | **Partial.** The original callback race is fixed. A new handover race remains. |
| 3 | High | Bound signal reaches a later wait | **Fixed.** Ready and running runs refuse bound delivery before insertion. |
| 4 | High | Undo marker precedes refund | **Fixed for the original sequence.** The posted refund now drains before the marker. The new drain race also affects this path. |
| 5 | High | Renamed cleanup retry escapes validation | **Fixed for cleanup.** Removed undo retries still escape validation. |

## Spec

### 1. High — Shipping can still execute before a missing approval is detected

`WorkflowContext.cs:206–209,616–630,659–688`  
`HandlerPump.cs:98–104`  
Spec 24 §2.4, line 93.

Record a part followed by an approval. Remove the approval and replay with `Task.WhenAll(Ship(), Part())`, where the saved part's read completes synchronously.

The first admission queues another admission behind delivery. Delivery then queues its `_delivered` update behind that second admission. The second admission forces the settled check while the prerequisite still appears undelivered.

I reproduced this with the existing suspension-test store.

| Call order | Read delay | Shipping calls | Shipping checkpoints |
|---|---:|---:|---:|
| Ship, part | 0 ms | **1** | **1** |
| Ship, part | 50 ms | 0 | 0 |
| Part, ship | 0 ms | 0 | 0 |
| Part, ship | 50 ms | 0 | 0 |

All four invocations eventually returned `NeedsAttention`. In the first case, the mismatch arrived after the effect was saved.

**Smallest fix:** Track replay completion through the callback that updates `_delivered`. Wait for that completion before treating replay as settled. Add the reversed call order to the regression test.

### 2. High — `QuiesceAsync` can close admission while a delivery is being queued

`WorkflowContext.cs:345–354,659–688,1559`  
`HandlerPump.cs:26–35`  
Spec 24 §§2.1 and 19.8.

The new drain checks `_pump.Queued` before checking `_inflight`. An off-pump operation can finish between those observations.

1. A posted callback starts an asynchronous event resolution.
2. The drain observes an empty pump queue.
3. The resolution queues its delivery and completes its tracked task.
4. The drain observes completed tasks and closes admission.
5. The event continuation attempts its follow-up step too late.

I reproduced this using the unchanged engine, an asynchronous test-store resolution and 8,500 previously completed resolutions to widen the timing window.

| In-memory probe | Lost follow-up steps |
|---|---:|
| Current check order | **3 of 5** |
| Reversed check order | 0 of 12 |

The failed invocations returned `Completed` with no follow-up checkpoint. These are controlled race observations, not production failure rates.

**Smallest fix:** Check `_inflight.All(t => t.IsCompleted)` first, then `_pump.Queued == 0`, under the existing lock on the pump. A handover publishes its delivery before completing its tracked task. Add a regression covering this interleaving and the undo path.

### 3. High — Removing an undo retry can permanently skip a refund

`WorkflowContext.cs:114–119,229–232,1559–1569`  
Spec 24 §§2.4 and 13.5.

The owner digest identifies the correct retry. The engine never checks that retry when an undo returns without calling another step.

1. A refund requests a five-second retry and parks.
2. Its timer resolves.
3. Replacement compensation code simply returns.
4. `UndoAsync` saves `undone`.
5. `Unfinished()` exempts undo contexts, so compensation completes.

My probe produced the following results.

| Replacement undo | Outcome | Checkpoints |
|---|---|---|
| Removed refund | **Completed** | **`undone`** |
| Renamed refund | NeedsAttention | None |
| Unchanged refund | Completed | `undo`, `undone` |

A subsequent activation skips the marked target permanently.

**Smallest fix:** After quiescence and before writing `undone`, check unvisited retry history belonging to the current target. Report `workflow_replay_mismatch` and leave the marker unsaved when the refund was removed.

### 4. Medium — Existing retries without owner digests lose replay protection

`WorkflowContext.cs:114–119,1032–1035`

A retry written by round 3 has no owner digest. Round 4 excludes it from `_unvisited`, including during ordinary handler replay.

I reproduced a renamed ordinary step executing once and returning `Completed` with the old retry representation. The same snapshot with the new digest returned `NeedsAttention` with zero replacement calls.

**Smallest fix:** Preserve the previous ordinary-handler check for retries without a digest, or explicitly require all pre-round-4 workflow histories to be discarded before deployment.

**Confidence:** High for the behavior. Its release impact depends on whether intermediate workflow histories must survive an upgrade. I have not counted it as a handoff blocker.

## Other round 4 checks

| Severity | Area and evidence | Assessment |
|---|---|---|
| High | `src/Runwick.Testing/MemoryWorkflowStore.cs:647–697` | **Fixed.** Both bound messages sent during the running invocation returned `stale_wait`. Reload found zero unconsumed messages. A later waiting invocation accepted one, and its resend returned `Duplicate`. No further binding fix needed. |
| High | `IWorkflowStore.cs:275–291`, `MemoryWorkflowStore.cs:658–691` | **Fixed.** A wrong payload was refused before insertion. A duplicate bypassed the type callback. The selected wait determines the contract under the store lock. |
| High | `PgWorkflowStore.cs:476–486`, `PgWorkflowStore.Steps.cs:121–125`, `SqliteWorkflowStore.cs:484–501`, `SqliteWorkflowStore.Steps.cs:115–119` | **Appears fixed.** Commit verification checks ownership and the live job lease before accepting a checkpoint. No additional engine-facing defect found. |
| Medium | `RedisWorkflowStore.cs:1371–1374,1425–1437,1482–1490` | **Appears fixed.** Newer active runs and newly due timers no longer advance the current sweep's end indefinitely. No additional engine-facing defect found. |

The SQL and Redis assessments are based on source inspection. I did not execute their integration suites.

## Standards

Two low-severity maintenance issues remain in the changed code.

- **Duplicated signal selection.** `MemoryWorkflowStore.cs:672–685` repeats the open-wait and timeout predicates. A later change could make validation and delivery disagree. Select the candidate once and validate that result.
- **Duplicated retry-owner construction.** `WorkflowContext.cs:116,864,1527–1537` reconstructs the undo scope separately when reading and writing retry ownership. Share the marker and owner calculation to prevent persisted identity drift.

Both are high-confidence judgment calls.

## Known gaps for Sol and the 24-hour soak

These remain independent of the blocking findings.

| Severity | Location | Sequence and smallest fix |
|---|---|---|
| Medium | `WorkflowContext.cs:755–772,822–849` | A synchronous history read invokes listeners while holding the context lock. Reserve the shared task under the lock and perform the read and measurement outside it. |
| Medium | `WorkflowContext.cs:767,795–799,838–844` | A missing scalar result records successful history telemetry before faulting. Validate required values before recording success. |
| Low | `WorkflowContext.cs:712–720,1186–1196,1490–1502,1542–1547` | Scalar delivery and validation remain duplicated. Centralize checked scalar handover. |
| Medium | `WorkflowContext.cs:162–185` | A crash followed by parallel replay can add incidental dependency edges. Track observations per continuation before relying on those edges as exact. |
| Medium | `WorkflowContext.cs:170–179,198–215,808–815` | Wide fan-out repeatedly scans growing collections. Measure maximum-width CPU usage and index membership where necessary. |
| Medium | `MemoryWorkflowStore.cs:275–278` | An accumulating unconsumed inbox enlarges every claim. Measure backlog pressure and consider bounded retrieval. |
| Medium | `src/Runwick.Redis/Lua/ops/cleanup.lua:249–266` | Multiple earlier expiry days can enter one daily summary. Group outstanding counts by their encoded UTC day. |
| Medium | `SqliteWorkflowTests.cs:418–453` | The revision-4 upgrade test seeds controls and receipts without an actual pending job. Seed one and verify its survival. |
| Medium | `MigrationTests.cs:207–243` | The upgrade rehearsal uses reconstructed historical state. Exercise a released producer and reader across the upgrade. |
| Medium | `RedisWorkflowTests.cs:571–622,836–882` | Interruption coverage remains incomplete. Extend it across park, continuation, settlement and purge publication. |

## Verification

- 45 suspension cases passed.
- 30 workflow harness cases passed.
- Additional in-memory probes reproduced all three blocking defects and the legacy retry behavior.
- Bound-signal and duplicate-before-type probes passed.
- `git diff --check 7b85e410 04325205` passed.
- The working tree remained clean. No files were edited.

**Final recommendation — Hold P0–P3 until the three high-severity defects are corrected and covered by regression tests.** The remaining known gaps can proceed to Sol's adversarial pass and the soak.