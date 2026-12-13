# Round 5 engine review

**Verdict — No. Hold P0–P3.** A remaining handover race can lose a follow-up step and permanently mark a refund as completed without executing it.

Reviewed `04325205` → `02f022a5` against `docs/spec/24-workflows.md`. All 79 existing suspension and harness cases passed. Additional in-memory probes reproduced the remaining blocker.

File references below are relative to `src/Runwick/Workflows/` unless otherwise indicated.

## Round 4 blocker disposition

| # | Severity | Finding | Status |
|---|---|---|---|
| 1 | High | Shipping executes before a missing approval is detected | **Fixed for the reported sequence.** Both call orders now stop shipping. A separate asynchronous delivery race remains. |
| 2 | High | Drain closes admission while delivery is being queued | **Partial.** The original observation order is corrected. Delivery can still finish before its continuation is attached. |
| 3 | High | Removed refund retry permits an undo marker | **Fixed for the reported sequence.** Open and resolved retries both prevent the marker. The separate delivery race can still close an undo prematurely. |
| 4 | Medium | Retries without owner digests lose replay protection | **Fixed for round 3 histories.** Earlier histories missing dependency metadata remain exposed. |

Confidence is high for all four assessments.

## Spec

### 1. High — A delivery can finish before the handler continuation is attached

**Handoff blocker. High confidence.**

`WorkflowContext.cs:164–180,365–371,677–719,1228–1229,1581–1606`  
`HandlerPump.cs:93–105`  
Spec 24 §§2.1, 2.4, 13.5 and 19.8.

The new replay counter and reversed drain check address the previously reported interleavings. A different ordering still breaks both guarantees.

1. A callback starts an asynchronous event resolution and returns.
2. The resolution finishes off the pump. `Handover.Core()` calls `Deliver()`, which queues the result.
3. The pump processes that result before `After()` has received and attached to its delivery task.
4. The pump records the result as delivered and completes its replay counter.
5. `After()` resumes off the pump and starts deserializing the payload. Its tracked `Core()` task is already complete.
6. The drain sees completed work and an empty queue. It closes admission or saves `undone`.
7. The handler continuation arrives too late to start the follow-up step.

I reproduced this with the unchanged engine, the suspension-test store, an asynchronously resolved event and a payload constructor that takes three milliseconds.

| Probe | Observed outcome |
|---|---|
| Ordinary handler | `Completed`, event resolved, zero follow-up calls and zero checkpoints |
| Compensation | `Completed`, only `undone` saved, zero refund calls |
| Replay retaining the approval | `NeedsAttention` before the continuation reached the approval |

The compensation case is decisive. A subsequent activation finds the marker and skips the target permanently.

I also tested a small in-memory change that creates the delivery completion source before starting the store work and lets the pump complete that same source.

| Stress probe | Current engine | Experimental change |
|---|---:|---:|
| Lost ordinary follow-up | 3 in 2,642 | 0 in 10,000 |
| Premature undo marker | 3 in 1,447 | 0 in 10,000 |

The current-engine probes stopped after three failures. These are controlled race observations, not production failure rates.

**Smallest fix:** Create and expose the delivery task before the asynchronous work can publish its result. Complete that task on the pump so the engine's result processing and the handler's continuation are attached before delivery can finish. Preserve the existing failure and suspension behavior. Add regression cases for ordinary delivery, compensation and unchanged replay.

### 2. Medium — Older retries without dependency metadata still escape replay validation

**High confidence in behavior. Release impact depends on supported history versions.**

`WorkflowContext.cs:115–120,217–219,243–252,1122–1123`

The new `Owned()` correctly includes a retry without an owner digest. However, `Overdue()` skips every operation whose `DependsOn` is null.

An earlier engine revision, `2e9ba984`, wrote retry waits with neither field populated.

1. A step named `charge` requests a parked retry.
2. The saved retry has no owner digest and no recorded dependencies.
3. Replacement code calls `charge-renamed`.
4. The retry enters `_unvisited`, but `Overdue()` ignores it.
5. The replacement executes, saves its checkpoint and completes.

I reproduced the following results for both ordinary handlers and cleanup.

| Retry representation | Open | Timer resolved |
|---|---|---|
| Missing digest, empty dependency list | `NeedsAttention`, zero calls | `NeedsAttention`, zero calls |
| Missing digest, null dependency list | `Completed`, one call | `Completed`, one call |

**Smallest fix:** Refuse an unvisited retry whose dependency metadata is unavailable before admitting a replacement effect. Add a regression with both fields null. Alternatively, explicitly exclude these earlier development histories from the upgrade contract.

I would keep this separate from the handoff blocker because round 3 already recorded dependencies.

### Other round 5 checks

| Severity | Location | Assessment |
|---|---|---|
| High | `WorkflowContext.cs:164–180,628–648` | **Fixed for synchronous replay.** Shipping beside a saved part, in either order, waits for delivery accounting and detects the removed approval. |
| High | `WorkflowContext.cs:1581–1599` | **Fixed.** Removing an owned refund retry leaves the marker unsaved. Unchanged compensation saves `undo` followed by `undone`. |
| High | `IWorkflowStore.cs:280–286`, `src/Runwick.Testing/MemoryWorkflowStore.cs:647–697` | **Fixed.** A throwing or rejecting type callback stores nothing. A subsequent valid signal succeeds, and its duplicate bypasses the callback. |
| High | `src/Runwick/Management/ManagementSession.Workflows.cs:905–916,962–976` | **Appears fixed.** Binding runs outside the transaction. An unloaded type and an incompatible payload both failed binding in my probes. Each retry asks the store to select the applicable wait again. |

No additional correction is needed for these specific sequences. Confidence is high, with provider transaction behavior assessed through source inspection.

## Standards

### Medium — The new race regression does not reliably exercise its intended interleaving

`tests/Runwick.Core.Tests/WorkflowSuspensionTests.cs:1358–1399`  
`docs/spec/07-test-plan-g1.md:166,177,256`

The test inserts 200,000 completed tasks through reflection, varies a microsecond delay and ignores two `SpinUntil` timeout results. It can pass without exercising the intended race. The new `Deliver()` also acquires the context lock before enqueueing, which changes where the race can occur.

**Smallest fix:** Use explicit barriers around delivery publication and continuation attachment. Assert the intended interleaving occurred, and cover the undo path too.

**Confidence:** High.

### Low — Three maintenance issues

| Location | Issue and smallest fix |
|---|---|
| `WorkflowContext.cs:117,882,1549–1559,1592` | Retry ownership reconstructs the undo scope in several places. Share the marker and scope calculation to prevent identity drift. |
| `WorkflowContext.cs:164–180,672–685` | The handover comment still suggests new-body deliveries are excluded from replay accounting. Clarify that only their preceding body work is excluded. |
| `WorkflowSuspensionTests.cs:1446–1462` | The test named “every phase” exercises only the ordinary handler. Add cleanup and compensation cases for digest-less retries. |

All three are high-confidence maintenance observations.

## Known gaps for Sol and the 24-hour soak

These remain independent of the blocking race.

| Severity | Location | Sequence and smallest fix |
|---|---|---|
| Medium | `WorkflowContext.cs:773–789,840–867` | A synchronous history read can invoke telemetry listeners while holding the context lock. Reserve the shared read under the lock and perform the read and measurement outside it. |
| Medium | `WorkflowContext.cs:785,813–817,856–862` | A missing scalar result can record successful history telemetry before faulting. Validate required values before reporting success. |
| Low | `WorkflowContext.cs:730–739,1213–1219,1516–1524,1564–1569` | Scalar read validation and delivery remain duplicated. Centralize checked scalar delivery. |
| Medium | `WorkflowContext.cs:184–200` | Crash recovery with parallel branches can introduce incidental dependency edges. Track observations per continuation before treating those edges as exact. |
| Medium | `WorkflowContext.cs:194–199,211–237,634–638,826–833` | Wide fan-out repeatedly scans growing collections and creates overlapping replay waits. Measure maximum-width CPU and memory consumption during soak. |
| Medium | `src/Runwick.Testing/MemoryWorkflowStore.cs:275–278` | An accumulating unconsumed inbox enlarges every claim. Measure backlog pressure and consider bounded retrieval. |
| Medium | `src/Runwick.Redis/Lua/ops/cleanup.lua:249–266` | Multiple earlier expiry days can enter one daily summary. Group outstanding counts by their encoded UTC day. |
| Medium | `SqliteWorkflowTests.cs:418–453` | The revision-4 upgrade test lacks an actual pending job. Seed one and verify its survival. |
| Medium | `MigrationTests.cs:207–243` | The upgrade rehearsal uses reconstructed historical state. Exercise a released producer and reader across the upgrade. |
| Medium | `RedisWorkflowTests.cs:571–622,836–882` | Interruption coverage remains incomplete. Extend it across park, continuation, settlement and purge publication. |

The engine findings have high confidence. The provider items are carried forward from round 4 and were not independently integration-tested in this review.

## Verification

- **49 suspension cases passed.**
- **30 workflow harness cases passed.**
- Additional in-memory probes reproduced lost follow-up steps, premature undo markers, false replay mismatches and the older retry-format gap.
- Signal refusal, duplicate-before-type and unknown-type probes passed.
- `git diff --check 04325205 02f022a5` passed.
- The working tree remained clean. No files were edited.

**Final recommendation — Hold P0–P3 until delivery publication and continuation attachment are ordered correctly.** The remaining compatibility, telemetry, performance and coverage gaps can proceed to Sol's adversarial pass and the 24-hour soak.