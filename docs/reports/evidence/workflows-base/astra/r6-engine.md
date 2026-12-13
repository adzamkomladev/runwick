# Round 6 engine review

**Verdict — Yes, proceed to P0–P3.** The round 5 handover blocker is fixed. I found no new production blocker in `02f022a5` → `75133b62`.

The regression tests still have a timing weakness. I also reproduced a pre-existing hang involving a throwing custom clock, which I would add to Sol’s adversarial pass.

File references are relative to `src/Runwick/Workflows/` unless otherwise indicated.

## Spec

### 1. High — Previous handover blocker fixed

**Confidence — High.**

`WorkflowContext.cs:164–180,680–724,1568–1585`  
`HandlerPump.cs:94–106`

The corrected sequence is sound for supported handler calls.

1. `Handover` creates the delivery completion source.
2. Store work begins and may queue delivery immediately.
3. The caller attaches to the source before the current pump item finishes.
4. The pump processes delivery and completes that same source.
5. The handler continuation is queued before replay accounting finishes.

The drain therefore sees the continuation before closing admission or saving an undo marker.

I forced the intended interleaving using an in-memory gated store and compared both revisions.

| Regression | Round 5 | Round 6 |
|---|---|---|
| Ordinary follow-up | Failed | 100/100 passed |
| Compensation refund | Failed | 100/100 passed |
| Unchanged approval replay | Failed | 100/100 passed |

The round 5 compensation probe actually saved `undone` before `undo`.

**Smallest fix:** None required in the round 6 delivery implementation.

### 2. Medium — A throwing custom clock can strand an admitted step

**Confidence — High. Pre-existing in both revisions.**

`WorkflowContext.cs:605,659–668,877–897`

1. An activation replays a step with an open parked retry.
2. `RunBodyAsync` evaluates `retry.DueAt > Now` before entering its exception handler.
3. An injected `TimeProvider.GetUtcNow()` throws.
4. The discarded `Task.Run` task faults without completing `admitted`.
5. `Handover` waits indefinitely. Even abandonment cannot finish the drain.

I reproduced this on both revisions. The invocation and its tracked work remained incomplete after abandonment.

**Smallest fix:** Catch exceptions around the `RunBodyAsync` await in `Admit` and complete `admitted` with the exception. The existing handover catch then records the fatal error. An in-memory version of this fix returned `Faulted`.

I consider this a separate hardening item because it requires a failing custom clock. The default clock does not present this failure in normal operation.

### 3. Low — The specification overstates attachment ordering

**Confidence — High.**

`docs/spec/24-workflows.md:7,530`  
`WorkflowContext.cs:682–700`

The specification says the caller attaches before store work starts. In practice, `Core()` invokes `work()` before `Handover` returns the task. The single-reader pump provides the necessary ordering because it cannot process delivery until the current item finishes.

**Smallest fix:** Document that the source exists before work starts and the caller attaches before the delivery item executes.

### Other completion paths

| Path | Assessment |
|---|---|
| Successful body, read or resolution | The pump completes the shared source with `true`. |
| Failed store operation | The failure sets the latch and completes the source with `false`. |
| Suspended operation | `After()` intentionally remains pending while the latch releases the runner. |
| Failed undo target read | `UndoAsync` returns without executing the undo or saving its marker. |
| Successful deferred undo target read | The undo runs on the handler pump and saves its marker after draining. |

I verified deferred undo reads with successful, missing, throwing and cancelled results. All produced the expected outcomes. A failed event resolution also faulted the activation.

The exclusion of pre-round-3 histories is documented and accepted.

## Standards

### 1. Medium — The barrier test can still miss its intended interleaving

**Confidence — High. Reproduced.**

`tests/Runwick.Core.Tests/WorkflowSuspensionTests.cs:1389–1425,1441,1466`  
`docs/spec/07-test-plan-g1.md:256`

The publication hook is useful, but the test still depends on `Task.Delay(1)` to force asynchronous completion.

1. The pump thread pauses long enough for the delay to expire before the await checks it.
2. The event resolution completes synchronously on the pump.
3. `Published` skips that delivery.
4. A later follow-up or refund publishes off the pump.
5. Its hold satisfies `Assert.NotEmpty`, and `made > 0` observes the previously constructed event payload.

I forced synchronous event completion in memory.

| Test | Result without holding the intended event |
|---|---|
| Ordinary follow-up | Passed |
| Compensation | Passed |
| Unchanged replay | Failed `Assert.NotEmpty` |

The sentinel proves that payload construction occurred before the sentinel ran. It does not independently prove when the handler continuation was queued.

**Smallest fix:** Replace both one-millisecond delays with a completion source using `RunContinuationsAsynchronously`, released by a subsequent pump item. Pass the operation ID to `Published` and require a hold for the intended event. Keep the existing outcome and checkpoint assertions.

### 2. Low — Test maintainability

**Confidence — High.**

| Location in `WorkflowSuspensionTests.cs` | Issue and smallest fix |
|---|---|
| `1381–1403` | `resumed` actually observes payload construction. Rename it to `payloadConstructed`. |
| `1549,1565,1582` | Three copies of the open/resolved retry loop can drift. Parameterize the test over retry state. |

## Known gaps for Sol and the 24-hour soak

The earlier gaps remain independent of the repaired delivery race.

| Severity | Location | Sequence and smallest fix |
|---|---|---|
| Medium | `WorkflowContext.cs:659–668,890` | A custom clock throws before retry handling enters its catch. Ensure admission always completes. |
| Medium | `WorkflowContext.cs:777–793,844–871` | A synchronous history read invokes telemetry under the context lock. Reserve the shared read under the lock and perform it outside. |
| Medium | `WorkflowContext.cs:789,817–821,860–866` | Missing scalar results can record successful telemetry before faulting. Validate required values before reporting success. |
| Low | `WorkflowContext.cs:734–742,1217–1222,1520–1528,1568–1573` | Scalar read and delivery handling remain duplicated. Centralize checked delivery. |
| Medium | `WorkflowContext.cs:184–200` | Crash recovery across parallel branches can introduce incidental dependency edges. Exercise reordered recovery and measure the impact. |
| Medium | `WorkflowContext.cs:194–199,211–237,634–638,830–837` | Wide fan-out repeatedly scans growing collections and creates overlapping replay waits. Measure maximum-width CPU and memory consumption. |
| Medium | `src/Runwick.Testing/MemoryWorkflowStore.cs:275–278` | Unconsumed inbox growth increases every claim. Measure backlog pressure and consider bounded retrieval. |
| Medium | `src/Runwick.Redis/Lua/ops/cleanup.lua:249–266` | Earlier expiry days can enter one daily summary. Group counts by their encoded UTC day. |
| Medium | `SqliteWorkflowTests.cs:418–453` | The upgrade test lacks an actual pending job. Seed one and verify survival. |
| Medium | `MigrationTests.cs:207–243` | The upgrade rehearsal reconstructs historical state. Exercise a released producer and reader across the upgrade. |
| Medium | `RedisWorkflowTests.cs:571–622,836–882` | Interruption coverage remains incomplete. Extend it across park, continuation, settlement and purge publication. |

Engine observations have high confidence. Provider items are carried forward and were not independently integration-tested this round.

## Verification

- **51 suspension cases passed.**
- **30 workflow harness cases passed.**
- **300 gated handover regression runs passed.**
- All three gated regressions detected the previous implementation.
- `git diff --check 02f022a5 75133b62` passed.
- Working tree clean. No files edited.

Tests ran through an in-memory Roslyn compilation and reflection runner because the workspace is read-only. I did not run the provider suites or the soak.

**Final recommendation — Proceed to P0–P3.** Correct the barrier setup before relying on it as deterministic regression evidence, and include the custom-clock failure in Sol’s pass.