**I found 15 high-severity and 9 medium-severity defects.** I would hold the release. The most serious issues can duplicate committed business writes, skip compensation, start effects after cancellation, or leave runs permanently stuck.

I reviewed `v0.3.0` through `719dbfc3` against spec 24, the delivery plan and the acceptance cases. This was a read-only source review. I inspected the tests and relevant provider implementations but did not execute the test suites or modify files.

File references below are relative to `src/Runwick/Workflows/` unless otherwise indicated. Confidence is **high** except where explicitly marked.

## Standards and cross-cutting guarantees

### High severity

1. **Job dispatch bypasses workflow start permissions.** `WorkflowDefinition.cs:113–114`, `WorkflowControl.cs:290–314`, `../Management/ManagementSession.cs:1121–1133`.

   A caller with only `Jobs.Dispatch` can dispatch `runwick.workflow.start`. Its handler starts the requested workflow without checking `Workflows.Start`. The management guard blocks only activation jobs. This violates §17.1 and WF14.

   **Smallest fix:** Refuse generic management dispatch of start intents, or require the workflow start permission on the activation queue.

2. **Retry reasons and exception messages leak through ordinary step reads.** `WorkflowContext.cs:445–456`, `../../Runwick.Contracts/Workflows.cs:170`, `../Management/ManagementSession.Workflows.cs:374`.

   A step throws an exception containing a secret, then succeeds on retry. The engine converts the exception message into a retry reason and stores it as the attempt's `ErrorCode`. Anyone with workflow read access receives that text without an audited error reveal. Truncating it to 256 characters does not protect it.

   **Smallest fix:** Store fixed, safe attempt codes. Keep free-text reasons and exception details behind the audited error reveal. Add a WF20 secret-injection test covering a successful retry.

3. **An expired job lease can still authorize a checkpoint.** `IWorkflowStore.cs:185–196`, `WorkflowContext.cs:542–550`.

   A worker loses its activation lease while executing a step. Before another activation claims the run, the old worker returns and saves its result. The workflow fence still matches its attempt ID. PostgreSQL's check at `src/Runwick.Postgres/Store/PgWorkflowStore.cs:352–360`, SQLite's at `SqliteWorkflowStore.cs:308–312`, and Redis's at `RedisWorkflowStore.cs:578–580` do not verify the live job lease.

   **Smallest fix:** Verify the backing job's current lease and attempt atomically with every workflow write, including caller-transaction checkpoints. Extend WF05 to cover the interval between lease expiry and retake.

4. **An ambiguous transaction commit can duplicate business writes.** `WorkflowContext.cs:436–448`, `src/Runwick.Postgres/Store/PgWorkflowStore.Steps.cs:34–45`.

   The transaction commits, its reply is lost, and the follow-up checkpoint read also fails. The engine catches that failure as an ordinary retryable body exception and immediately runs the transaction again. The checkpoint insertion tolerates conflicts at `PgWorkflowStore.cs:393`, so the second set of business writes can commit too. This breaks the caller-transaction guarantee in §15.3.

   **Smallest fix:** Propagate an unresolved commit as an activation fault. Resolve the checkpoint before authorizing another body execution, and reject a conflicting checkpoint insertion inside the business transaction.

### Medium severity

5. **The serializer allocates the entire value before enforcing its limit.** `WorkflowDefinition.cs:251–255`.

   A step returns a very large collection. `SerializeToUtf8Bytes` allocates the complete representation before the 256 KiB check runs. An unbounded enumerable can exhaust the worker's memory. This violates the bounded serialization rule in `docs/architecture/identity-and-serialization.md:88`.

   **Smallest fix:** Reuse `BoundedBufferWriter` with the applicable workflow byte limit.

6. **Telemetry can hide a successfully committed rerun.** `WorkflowControl.cs:63–83`.

   The rerun commits. The extra `GetAsync` used solely to obtain the metric label fails or is cancelled. The caller receives an exception instead of the committed command reply.

   **Smallest fix:** Carry the workflow name in the command reply or make that telemetry lookup best-effort.

7. **Wait-duration metrics can be duplicated or omitted.** `WorkflowTelemetry.cs:49–55`.

   The engine identifies the wait responsible for a wake by timestamp equality. Two waits resolved in the same millisecond can both be counted again on a subsequent claim. A paused wake resumed later can be missed because its eligibility timestamp changed. This violates §19.1.

   **Smallest fix:** Return the exact resolved wait IDs with the fresh claim and record only those waits.

## Workflow specification and acceptance cases

### High severity

8. **A successful handler return after suspension becomes a cancellation fault.** `WorkflowContext.cs:159–171`.

   A handler starts an unanswered event wait, ignores its task and returns a value. The pending wait prevents the success branch, but the next `task.IsCompleted` branch creates an `OperationCanceledException`. The activation faults instead of parking. The existing suspension tests do not exercise this exact return path.

   **Smallest fix:** Return `Park` when a successful handler has pending waits. Restrict the fault branch to genuinely faulted or cancelled tasks. Add the ignored-task case from WF24.

9. **Some orchestration failures receive unlimited fresh execution budgets.** `WorkflowActivationHandler.cs:207–221`.

   A handler throws an unrelated `OperationCanceledException`. Even on its last execution, `Fault` rethrows. The backing job eventually fails while the run remains `running`. Recovery creates another activation with a fresh budget. A handler-level `PermanentJobFailureException` can cause the same cycle by ending the backing job early.

   **Smallest fix:** Distinguish genuine worker cancellation and ownership loss from handler faults. Normalize other handler exceptions into retryable orchestration failures, then settle the run on exhaustion.

10. **Cancellation can start queued bodies and additional retries.** `WorkflowContext.cs:195–205,387–428,486–506`.

    Start 33 parallel steps and block the first 32. Cancel the run and release one body. The 33rd passes the semaphore using `_ct`, which abandonment does not cancel, and executes despite the latch. A short retry already sleeping can similarly start another attempt after cancellation. This violates §8 and WF08.

    **Smallest fix:** Check abandonment immediately before every new try, including after semaphore acquisition and retry delays. Drain only bodies that had already started.

11. **A run can execute normal effects after its deadline.** `WorkflowActivationHandler.cs:91–117,254–269`.

    An initial activation sits in a queue until after its deadline. It is claimed before the deadline job or recovery pass runs. The handler starts immediately, while the watcher waits at least 20 ms before checking the store. A fast charge can execute before the timeout is latched. The finish guard prevents a late success but cannot undo the charge.

    **Smallest fix:** Latch a due deadline under the claim transaction before returning the snapshot for normal execution.

12. **Parallel replay can reject unchanged workflow code.** `WorkflowContext.cs:80,324–345`.

    Two parallel branches start `A1` and `B1`. Both save, then the worker dies before `A2`. On replay, `A1` returns synchronously, so its branch reaches `A2` before the second branch calls `B1`. `A2` now occupies ordinal 1, previously assigned to `B1`. The engine reports a replay mismatch even though the code and keys are unchanged.

    **Smallest fix:** Compare ordinals within a stable branch or parallel group. Avoid treating the scheduling order of independent continuations as a durable dependency. Add a multi-step keyed fan-out crash test for WF02.

13. **Removed or reordered saved steps can escape mismatch detection.** `WorkflowContext.cs:324–352,159–162`.

    A run saved `charge` followed by `ship`. A deployment removes `charge`, or reverses the two calls. The engine accepts a saved identity without validating its recorded position. It also never checks whether all expected history was visited before completing. The changed handler can publish success while silently skipping recorded work.

    **Smallest fix:** Validate saved serial-step order and check for unmatched required history before completion or new effects, while preserving legitimate keyed parallel replay.

14. **A failed parallel step can disappear behind an indefinite wait.** `WorkflowContext.cs:262–269,364–367,524–528`.

    A step body starts, then a sibling suspends on an indefinite event. The body subsequently fails permanently. Its failure is saved, but `Settle` suppresses the outcome because the context is latched. The `StepAsync` wrapper never calls `Attention`, and the run parks waiting for an event that may never arrive.

    **Smallest fix:** Record unhandled `StepAsync` failures as attention outcomes before suppressing the user continuation. Preserve the separate `TryStepAsync` semantics.

15. **A crash loses a parked retry's due time.** `WorkflowContext.cs:374–381,497–501`.

    A step asks for a one-hour retry. Its attempts commit successfully, then the worker crashes before `ParkAsync` persists the timer. The next activation sees prior attempts with no retry wait, so it executes immediately. An external rate limit can be violated.

    **Smallest fix:** Persist the retry due instant atomically with its attempt records and reconstruct the pending timer from that durable information. Inject a crash between these two calls in WF04.

16. **Compensation can mark an effect undone without performing its undo.** `WorkflowContext.cs:76–80,884–903`, `WorkflowActivationHandler.cs:103–110`.

    Two charged items use an undo step named `refund`. The first item's refund and `undone` marker commit, then the worker crashes. Replay skips the first target. The second target now gets refund occurrence zero and reuses the first target's saved result. Its own marker is written despite no second refund. Separate compensation commands have the same problem.

    **Smallest fix:** Scope undo step identities, wait identities, occurrences and ordinal checking to the target step ID and generation. WF34 currently tests only one compensation target.

17. **Compensatable effects have no durable identity before dispatch.** `WorkflowContext.cs:374–428`, `WorkflowDefinition.cs:90–106`.

    A registered compensatable charge succeeds externally, then the worker dies before saving its result. No step record identifies the uncertain charge. Cancellation can proceed to cleanup without durable evidence of the effect, and operator compensation requires a succeeded step. This misses the exception required by §2.5, the delivery plan's cleanup rule and WF29.

    **Smallest fix:** Persist a fenced pending identity for registered compensatable effects before calling their bodies. Preserve an explicit uncertain outcome until reconciliation.

18. **Cleanup can enter an endless activation loop.** `WorkflowActivationHandler.cs:142–150,185–189`, `WorkflowContext.cs:963–987`.

    `OnAbandonedAsync` calls `ContinueAsNewAsync`. The store refuses continuation because abandonment is already latched. The activation reloads the same run and invokes cleanup again indefinitely, consuming a worker slot and repeatedly accessing the store.

    **Smallest fix:** Reject continuation during cleanup and settle the original cancellation or timeout with failed cleanup, as the compensation branch already does.

### Medium severity

19. **Changed wait and child contracts can silently reuse old outcomes.** `WorkflowContext.cs:596–619,691–705,777–790,846–855`.

    A deployment changes a group member's payload type while retaining its address, changes a child's input while retaining its name, or changes a sleep's requested duration. The current identities omit those semantic fields. Replay can deserialize compatible old data under the new contract or reuse the wrong child result. WF27 explicitly requires detecting these changes.

    **Smallest fix:** Persist and compare a semantic digest for each operation, including declared types, canonical child input and requested duration or absolute deadline.

20. **Start deduplication ignores version and policy changes.** `WorkflowDefinition.cs:155–178,262`, `../../Runwick.Testing/MemoryWorkflowStore.cs:320–325`.

    Start version 1 with a business ID. Start version 2 with the same serialized input and business ID, or change the deadline. The input-only hash returns the existing run as an identical start. The delivery plan's start-identity rule requires a conflict for a changed pinned version or policy.

    **Smallest fix:** Fingerprint the canonical input, pinned version, queue and effective start policy together.

21. **Child and continuation version selection can remain on an older version.** `WorkflowDefinition.cs:143–155`, `WorkflowActivationHandler.cs:87`, `WorkflowContext.cs:870–873,973–981`.

    Register distinct v1 and v2 input classes under one workflow name. A v1 handler passes its existing input type to continuation. `ForInput` searches only that CLR type, so the successor remains v1 despite v2 being registered. Sections 9 and 10 describe the newest-version behavior.

    **Smallest fix:** Resolve the newest definition by workflow name and explicitly validate or upgrade the supplied input before creating the successor or child.

22. **The harness cannot advance time through a running activation's deadline.** `../../Runwick.Testing/WorkflowHarness.cs:116–135,381–391`.

    A handler awaits `Task.Delay(Timeout.Infinite, ct)`. Calling public `AdvanceTimeAsync` waits for the pump to become idle before moving the clock. The handler needs the clock to move before it can finish. The harness times out. The existing WF08 deadline test bypasses this with internal `Clock.Set` at `tests/Runwick.Core.Tests/WorkflowHarnessTests.cs:792–793`.

    **Smallest fix:** Allow the clock to advance to a running activation's deadline before waiting for idleness. Rewrite that test using only public harness methods.

23. **Harness fakes and crash points do not cover cleanup.** `../../Runwick.Testing/WorkflowHarness.cs:487–490`.

    A test registers a fake refund step and cancels a run. Only the normal handler receives `HarnessWorkflowContext`. Cleanup receives the production context directly, so the real refund body runs and an armed cleanup crash point never fires. This contradicts §20.2.

    **Smallest fix:** Decorate the cleanup delegate too, using its separate wait identity namespace.

24. **The harness retries synchronous permanent child-job failures.** `../../Runwick.Testing/WorkflowHarness.cs:357–373`.

    A child throws `PermanentJobFailureException` before returning its task. Reflection wraps the exception in `TargetInvocationException`, so the permanent-failure catch misses it and the generic catch retries the child. The existing child test checks the final error but never asserts the failed child's invocation count.

    **Smallest fix:** Unwrap reflection exceptions before classification or use the compiled typed invoker. Assert one execution for both synchronous and asynchronous permanent failures.

## Coverage and verification

The highest-priority missing regression cases are the lease-expiry window, ambiguous transaction commit with failed verification, multi-target compensation across a crash, cancellation with 33 queued bodies, ignored waits, asynchronous multi-step parallel replay, and the public harness deadline path.

I found no separate serious defect in the workflow hosting registrations or the ordinary single-event and group winner-selection logic. The replay contract, cancellation, fencing and telemetry issues above still affect those paths.

`git diff --check` passed for all 16 scoped files. The working tree remained clean.