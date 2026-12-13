**I would block this change.** The new handler context introduces replay failures, cancellation deadlocks and races that can start unwanted effects.

I reviewed `719dbfc3..2e9ba984` and ran isolated, in-memory .NET probes against both revisions using the actual `WorkflowContext` and `HandlerPump` source with substitute storage and telemetry. I made no file changes.

## Standards and operational safety

### 1. High — A throwing callback permanently stops the pump

`src/Runwick/Workflows/HandlerPump.cs:44`  
`src/Runwick/Workflows/WorkflowContext.cs:125`

A callback posted through the synchronization context throws. `PumpAsync` faults, but its task is discarded. Subsequent handler continuations remain queued forever, and the invocation continues holding its worker slot.

I reproduced this with a throwing `Post` followed by `await Task.Yield()`.

**Smallest fix:** Catch callback exceptions, propagate them to the invocation's fatal latch and observe the pump task throughout its lifetime.

**Confidence:** High, reproduced.

### 2. High — Cancellation registrations can deadlock abandonment

`src/Runwick/Workflows/HandlerPump.cs:18–19`  
`src/Runwick/Workflows/WorkflowContext.cs:239–254`

A handler registers a cancellation callback using `useSynchronizationContext: true`. A running step awaits something released by that callback. When cancellation arrives, .NET invokes `Send`, which throws `NotSupportedException`. `Abandon` swallows the resulting aggregate exception. The callback never executes, and draining waits forever.

The same probe completed on the base revision.

**Smallest fix:** Support synchronous cancellation dispatch safely, including calls originating outside the pump, and keep the pump available until cancellation callbacks and running bodies settle.

**Confidence:** High, reproduced.

### 3. High — Queued step bodies can begin after cancellation

`src/Runwick/Workflows/WorkflowContext.cs:403–407,447–452,489`

`Task.Run` creates a window between accepting a step and beginning its body. Cancellation can arrive during that window. `RunBodyAsync` acquires the semaphore using `_ct`, although abandonment cancels `_user`. It then invokes the body without checking abandonment.

A payment body that ignores its token can therefore begin after cancellation. I reproduced this with a single queued body, and with 32 queued bodies behind 32 running bodies.

**Smallest fix:** Check abandonment before admitting each body and retry, coordinate admission with the abandonment lock, and register in-flight work before scheduling it. Preserve draining for bodies already admitted.

**Confidence:** High, reproduced. Violates §8 and WF08.

### 4. High — Large fan-outs make edge recording prohibitively expensive

`src/Runwick/Workflows/WorkflowContext.cs:101–117,369`  
`src/Runwick/Workflows/WorkflowDefinition.cs:186–189`

Two successive `Task.WhenAll` batches of 5,000 steps fit the documented 10,000-step limit. Every second-batch step copies the first batch's 5,000 IDs.

That produces approximately:

- 25 million stored dependency references.
- 1.625 GB of uncompressed SQL dependency text.
- 62.5 billion string comparisons in `RemoveAll(dependsOn.Contains)` as the second frontier grows.
- 67 MB of dependency IDs in a 200-step management page.

The comparisons run under the context lock, occupying the pump and increasing worker starvation risk.

**Smallest fix:** Share immutable dependency sets across siblings, use hash-based subtraction, deduplicate identical sets in storage and enforce byte-bounded reads.

**Confidence:** High, based on the algorithm. Violates the bounded replay requirement and WF31/WF42.

## Spec and replay correctness

### 5. High — Identical parallel handler code can fail replay

`src/Runwick/Workflows/WorkflowContext.cs:377–390,420–428`  
`src/Runwick/Workflows/HandlerPump.cs:24–32`

Consider two concurrent branches, `A → C` and `B → D`. The original invocation saves A and B, then C at ordinal 2, and crashes before D is saved.

On replay, delivery of A and B is queued. The internal `ConfigureAwait(false)` continuations can resume in a different order. If D reaches the context first, ordinal 2 already belongs to C, so unchanged code receives `workflow_replay_mismatch`.

My probe produced **182 false mismatches in 500 replays**, compared with zero on the base revision.

**Smallest fix:** Preserve recorded parallel branch ordering when replaying continuations and match independent branches by stable identity without treating a different sibling resumption order as a rename.

**Confidence:** High, reproduced. Violates §2.4, §19.8 and WF02.

### 6. High — A saved failure can lose its `needs_attention` transition

`src/Runwick/Workflows/WorkflowContext.cs:309–313,396–398,425–428,935–944`

After replaying a successful prefix, the handler starts a previously failed `StepAsync` alongside an event wait. The failure now waits for pump delivery before setting attention. The event wait can latch and the runner can return `Park` first.

I observed **410 incorrect parks in 1,000 trials**. A separate probe also showed that a new sibling effect could start beside a known failed step.

The child failure path has the same ordering problem.

**Smallest fix:** Apply terminal failure decisions synchronously when their saved state is known, before scheduling result delivery. Ensure the drain observes pending failure decisions.

**Confidence:** High, reproduced for steps. Violates §4 and WF24.

### 7. Medium — Dependency edges differ between live execution and replay

`src/Runwick/Workflows/WorkflowContext.cs:107–118,396,420–428,560–561`

Start slow A, await fast B, then invoke C before awaiting A. Live execution records C depending on B alone. After a crash with A and B saved, replay delivers both before C resumes, so C records A and B.

I reproduced exactly that difference. A parked retry makes it particularly problematic because the first attempt saves no step row containing its original dependencies.

**Smallest fix:** Preserve the original dependency set when saving parked attempts, and track dependencies associated with the handler's actual continuation instead of relying exclusively on the global delivery frontier.

**Confidence:** High, reproduced. Violates §19.8.

### 8. Medium — Compensation escapes the handler context

`src/Runwick/Workflows/WorkflowActivationHandler.cs:103–110`

The compensation loop awaits `UndoAsync` with `ConfigureAwait(false)`. After the first asynchronous undo, subsequent compensation handlers can execute outside the pump, even when the developer follows every documented handler restriction.

In my probe, all ten second compensation callbacks executed without the pump.

**Smallest fix:** Capture the handler context in the compensation loop or explicitly dispatch every compensation callback through the pump.

**Confidence:** High, reproduced.

### 9. Medium — The critical path loses dependencies through instantaneous waits

`src/Runwick/Management/WorkflowAnalyzer.cs:118,219–222`

For `A → already-buffered approval → B`, all three providers can record identical creation and resolution timestamps for approval. `Intervals` removes that zero-duration wait. The critical-path walk then permits only B and approval, excluding A despite its recorded dependency.

**Smallest fix:** Follow dependencies transitively through operations without surviving intervals, using a visited set.

**Confidence:** High. Violates §19.6.

### 10. High — Recorded prerequisites are never validated before replay

`src/Runwick/Workflows/WorkflowContext.cs:385–398`

A run consumes approval and saves `book`. A replacement handler removes approval but retains `book` with its original identity and result type. Replay accepts `book` and permits a subsequent effect despite its recorded prerequisite never being reached.

The plan explicitly requires checking recorded dependencies before reusing saved values (`docs/plans/durable-workflows-plan.md:306`).

**Smallest fix:** Validate required recorded predecessors before reuse, allowing independent parallel siblings to finish in either order. Latch a replay mismatch when a prerequisite is missing.

**Confidence:** High. This is an existing validation gap left open by the new feature.

## Areas without serious findings

- **Store mappings:** PostgreSQL and SQLite column positions, parameter bindings, fork copies and supplied results appear consistent. Redis and memory mappings preserve dependency lists.
- **Step context isolation:** Ordinary step bodies executed outside the handler synchronization context in my probes.
- **Idle pump:** The asynchronous channel reader does not itself reserve a blocked thread while idle.

The added tests cover a simple fan-out and complete join. They miss partial joins, multi-operation parallel branches, cancellation registrations, queued-body cancellation, pump faults, instantaneous waits and large dependency sets.

I did not run the full provider integration suites. The runtime reproductions establish behavior in the isolated engine, while the storage findings are based on source inspection.