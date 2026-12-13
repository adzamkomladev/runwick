# Workflows fix review — `2e9ba984` → `570a00a6`

**I would hold the release.** The fixes improve suspension, retry persistence, compensation identity and error handling. However, the merged implementation can still report a rolled-back transaction as successful, reject unchanged workflow code, dispatch effects after skipped approvals and lose unresolved commit outcomes.

I reviewed all 34 findings from `engine.md` and `edges.md`, the revised specification, the changed tests and relevant provider code.

| Earlier report | Complete | Partial | Missing or deferred |
|---|---:|---:|---:|
| Engine | 13 | 10 | 1 |
| Edges | 4 | 6 | 0 |
| **Total** | **17** | **16** | **1** |

I ran isolated, in-memory .NET probes using the actual `WorkflowContext`, `HandlerPump`, workflow value and contract sources, with substitute storage and telemetry. I also exercised the repository's SQLite checkpoint SQL against an in-memory database.

File references are relative to `src/Runwick/Workflows/` unless otherwise indicated. Confidence is **high** except where explicitly marked.

## Standards and cross-cutting guarantees

### 1. High — A rolled-back transaction can be reported as successful

**Engine 4 and 17 — Partial. New interaction between the fixes.**

`WorkflowContext.cs:558–563,633–637,670–677`  
`src/Runwick.Postgres/Store/PgWorkflowStore.Steps.cs:67–86,112–116`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.Steps.cs:49–68,73–74`

1. A compensatable caller-transaction step saves its `pending` row.
2. The business transaction updates that row to `succeeded` and writes the business data.
3. Commit fails. The transaction rolls back, leaving the original `pending` row.
4. Both providers' verification queries accept the existence of **any** step row as proof of commit.
5. The provider sets `step.Saved = true`. The engine returns the successful result without saving another checkpoint.

I reproduced this with the SQLite schema and checkpoint SQL, using a deferred foreign-key violation at commit. The verification query returned one matching row, its state was `pending`, and the business table was empty.

The exclusive checkpoint insertion and unresolved-outcome exception handling fix the original ordinary duplicate-write sequence. The new pending state invalidates the verification assumption.

**Smallest fix:** Require a successful checkpoint matching the intended generation and try. A pending row alone cannot establish that the transaction committed. Add a compensatable caller-transaction rollback test for both SQL providers.

### 2. High — An earlier fault can hide an unresolved commit

**Engine 4 — Partial. New merge defect.**

`WorkflowContext.cs:243–246,333–340,633–637,710–713`  
`WorkflowActivationHandler.cs:222–247`

The two new `StoreOutcomeUnknownException` catches are correct individually. A single unresolved transaction ends the activation without an inline retry, including on the last execution.

The problem is `_fatal ??= ex`.

A parallel step's save fails first. Another step then loses both its commit reply and its verification read. The drain observes both, but retains only the first exception. On the final execution, `Fault` can settle the run as failed despite the second transaction remaining unresolved.

I reproduced the exception precedence with an earlier pump fault followed by an unresolved transaction. The invocation returned the ordinary exception.

**Smallest fix:** Give unresolved outcomes and ownership loss precedence over ordinary faults throughout the drain. Test both exception orders, including the last execution.

### 3. High — Lease enforcement still has time-of-check gaps

**Engine 3 — Partial.**

`src/Runwick.Sqlite/Store/SqliteWorkflowStore.Steps.cs:28–38`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.cs:19–22,371–379`  
`src/Runwick.Postgres/Store/PgWorkflowStore.cs:403–411`

SQLite captures `tx.Now` before calling the user's transactional body. A body can hold the writer beyond the activation lease. The subsequent checkpoint compares lease expiry against the earlier timestamp and can commit after expiry.

PostgreSQL's ordinary fence evaluates its job-lease predicate in the update that acquires the workflow row lock. Contention can separate predicate evaluation from obtaining that lock. The claim path explicitly avoids this problem by locking first.

Redis's commit-time `@live` guard addresses the original interval correctly.

**Smallest fix:** Sample the clock immediately before the fenced checkpoint, after acquiring the necessary lock. On PostgreSQL, explicitly acquire the workflow lock before checking the live job.

**Confidence:** High for SQLite, medium for the PostgreSQL contention case.

### 4. High — Child input hashing bypasses serialization limits

**Engine 5 — Partial.**

`WorkflowDefinition.cs:285–305`  
`WorkflowContext.cs:1112–1115`  
`WorkflowStartIntent.cs:20–25`

Ordinary workflow inputs and results now use `BoundedBufferWriter`, which fixes the original allocation problem.

The new child digest serializes the input with `int.MaxValue`. A large or unbounded child collection can exhaust the worker before the child workflow's 256 KiB validation or the job payload limit runs.

The start-intent helper also still constructs an entire `JsonElement` before enforcing a workflow input limit.

**Smallest fix:** Apply `MaxInputBytes` for child workflows and the job payload limit for child jobs while computing the digest. Reuse those bounded bytes for validation and dispatch where possible.

This violates `docs/architecture/identity-and-serialization.md:88`.

### 5. High — Fork authorization checks a different queue from the one used

**New integration defect. Engine 1's original dispatch bypass is fixed.**

`WorkflowControl.cs:199–201,289–290`  
`src/Runwick/Management/ManagementSession.Workflows.cs:38–47,925–929`  
`src/Runwick.Postgres/Store/PgWorkflowStore.Control.cs:245`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.Control.cs:244`  
`src/Runwick.Redis/Store/RedisWorkflowStore.Control.cs:264`

A management host uses activation queue B. The source run belongs to queue A. An operator has fork permission on A and start permission on B.

Management authorizes B. All three stores replace the proposed destination queue with A. The fork therefore starts on a queue where the operator lacks start permission.

**Smallest fix:** Preserve the authorized destination queue when constructing the fork in each store. Add a cross-queue execution test that checks the actual staged activation.

### 6. Medium — Start and child fingerprints are not canonical

**Engine 19 and 20 — Partial.**

`WorkflowDefinition.cs:200–203,312–320`  
`WorkflowContext.cs:1112–1115`  
The three fork implementations cited above.

The new start digest includes version, queue and effective timeout. That part is correct.

Two problems remain.

- Reordering dictionary properties changes the raw serialized bytes and therefore the digest. I reproduced unequal start fingerprints for equivalent dictionaries inserted in opposite orders. Equivalent child inputs can likewise produce a false replay mismatch.
- Fork bindings still use `InputDigest(input)`. A later direct start with the fork's business ID and identical input, version, queue and timeout computes `StartDigest` and conflicts.

**Smallest fix:** Use one bounded, validated canonical JSON hashing implementation for workflow and child inputs. Compute fork bindings with the same effective start fingerprint as direct starts.

This also addresses duplicated hashing logic and WF27's field-order requirement.

### 7. High — Large histories remain expensive to load

**Edges 4 — Partial. The separate claim-load deferral is confirmed.**

`WorkflowContext.cs:88–94,122–145,154–165`  
`WorkflowDefinition.cs:234–247`  
`src/Runwick.Postgres/Store/PgWorkflowStore.cs:357–385`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.cs:317–340`  
`src/Runwick.Redis/Store/RedisWorkflowStore.cs:354–370,644`

The 16-dependency cap removes the original 25-million-reference storage explosion. Hash-based subtraction also eliminates the worst nested comparison cost.

However, every delivery still scans the growing frontier, and admissions can scan all remaining saved history. More importantly, claims still materialize the complete step results, waits and inbox.

Ten thousand 256 KiB step results alone amount to approximately 2.44 GiB of payload before object and transport overhead.

**Smallest fix:** Load bounded metadata and fetch result bytes on demand against a consistent revision. Replace repeated frontier scans with indexed membership and removal. Measure the documented maximum fan-out under WF31/WF42.

### 8. Medium — Wait-duration metrics remain unreliable

**Engine 7 — Missing, intentionally deferred.**

`WorkflowTelemetry.cs:49–55`

The timestamp-equality test is unchanged. Two waits resolved in the same millisecond can be counted again on a subsequent claim. A paused wake can lose its original eligibility timestamp and disappear from the metric.

**Smallest fix:** Return the exact resolved wait IDs with a fresh claim and record only those waits.

## Spec and replay correctness

### 9. High — Unchanged parallel code still fails replay

**Engine 12 and edges 5 — Partial. Reproduced in 100 of 100 trials.**

`WorkflowContext.cs:129–159,473–498`  
`HandlerPump.cs:68–80`

Consider parallel branches `A → C` and `B`.

1. B is slow. A and C save successfully.
2. The worker dies before B saves.
3. Replay queues delivery of A followed by admission of B.
4. Delivery marks A as delivered and queues its handler continuation behind B's admission.
5. B's admission sees C as unvisited with all its dependencies delivered.
6. `Overdue()` incorrectly reports that C was removed.

The existing regression test at `tests/Runwick.Core.Tests/WorkflowSuspensionTests.cs:364–391` saves both initial branches. It misses this asymmetric crash.

**Smallest fix:** Distinguish a delivered result from one whose resumed handler has finished issuing its calls. Defer admission checks until the relevant runnable replay continuations have executed.

### 10. High — Skipped prerequisites can still authorize a new effect

**Engine 13 and edges 10 — Partial. Reproduced.**

`WorkflowContext.cs:154–178,259–281,435–460,481–498,1137–1143`

I confirmed three remaining cases.

- A handler previously consumed approval and saved `book`. Replacement code replays `book` and starts a new child job without approval. The invocation returns `Park` with the new child, which the store can dispatch.
- Reversing two saved serial steps completes successfully. The revised spec explicitly permits reordered saved operations, weakening the original order requirement.
- Removing an approval that depended on 16 recorded results allows the handler to complete. `Overdue()` excludes that wait, and `Unfinished()` checks all saved steps but only overdue waits.

The existing removed-approval test succeeds because its next effect is an ordinary step, which goes through `Admit`.

**Smallest fix:** Validate required recorded predecessors before reusing saved values, check skipped history before staging children, and check every required wait at return regardless of dependency truncation. Preserve independent keyed branches.

### 11. High — Cancellation can still race body entry and create phantom compensation targets

**Engine 10 and 17, edges 3 — Partial. Reproduced.**

`WorkflowContext.cs:305–315,556–584,614–621`

The new checks stop the ordinary queued-body and delayed-retry cases. Two windows remain.

First, the pending checkpoint occurs before the abandonment check. I queued 40 compensatable steps, blocked the first 32, abandoned the invocation and released them.

| Observation | Count |
|---|---:|
| Bodies entered | 32 |
| Pending checkpoints written | 40 |
| Successful checkpoints written | 32 |

The remaining eight steps are eligible for operator compensation despite never entering their bodies.

Second, cancellation can occur after reading `_abandoned` and before invoking `body(context)`. I reproduced this by triggering abandonment during the subsequent clock read. The body entered with its cancellation token already cancelled.

**Smallest fix:** Coordinate admission with abandonment before creating a pending checkpoint and immediately before handing execution to the body. Preserve uncertainty only for effects that could actually have been dispatched.

### 12. High — Pending steps can be executed again after compensation

**Engine 17 — Partial. New interaction with operator controls.**

`WorkflowContext.cs:450–465,539,1153–1181`  
`src/Runwick.Postgres/Store/PgWorkflowStore.Control.cs:145–188,285–335`  
`src/Runwick/Management/ManagementSession.Workflows.cs:662–673`

A charge remains pending alongside a failed sibling. The run enters `needs_attention`. An operator compensates the pending charge, producing an `undone` marker, then retries the failed sibling.

Normal replay treats the pending charge as executable work. It never consults the corresponding `undone` marker. The charge can run again under an already-compensated generation.

I reproduced body execution from a snapshot containing both a pending step and its matching undo marker.

There is also a visibility mismatch. Compensation preview still filters to succeeded steps, although the stores now accept pending ones.

**Smallest fix:** Represent reconciled pending effects explicitly. Refuse normal execution of an already-compensated pending identity until an operator deliberately creates a new generation. Align preview eligibility with execution.

### 13. High — A fork can duplicate an uncertain effect

**New defect introduced by pending checkpoints.**

`WorkflowContext.cs:450–465,539`  
`src/Runwick.Postgres/Store/PgWorkflowStore.Control.cs:253–262`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.Control.cs:252–261`  
`src/Runwick.Redis/Store/RedisWorkflowStore.Control.cs:273–279`

A compensatable charge is pending while a later parallel step finishes. An operator forks from that later step. The provider copies the earlier pending row as inherited history.

The fork executes the pending charge because it has no successful result. Its idempotency key includes the fork's new run ID, so the source charge and fork charge can both take effect. Compensation of the inherited row is then refused.

**Smallest fix:** Reject a fork or rerun cut that would inherit an unresolved pending effect. Require reconciliation first.

### 14. High — Compensation can save its completion marker before the refund starts

**Engine 16's identity fix is complete. This is a separate remaining crash window. Reproduced.**

`WorkflowContext.cs:469–474,1169–1181`

A compensation callback initiates `StepAsync("refund", ...)`, ignores the returned task and returns successfully.

The refund is waiting for its pump admission. `UndoAsync` saves the `undone` marker immediately. A crash at this point causes replay to skip the target permanently.

My probe observed the marker already saved when the refund body entered.

**Smallest fix:** Drain the target's admitted operations and check their outcomes before saving its marker. Alternatively, reject a compensation callback that returns with unfinished durable operations.

### 15. High — Renaming a parked retry bypasses its saved delay

**New replay gap adjacent to engine 15. Reproduced.**

`WorkflowContext.cs:90–95,463–465,540–545,692–700`

A non-compensatable step records a retry due in one hour. The worker crashes before parking. Replacement code renames the step.

The stored retry wait is excluded from `_unvisited`, and no saved step row exists. The new identity finds no matching prior attempts or retry wait and runs immediately.

My unchanged replay parked correctly. The renamed replay completed immediately.

**Smallest fix:** Persist the logical step identity and digest with a parked retry, then include unfinished retry histories in replay validation.

### 16. Medium — Group digests can associate the wrong type with an address

**Engine 19 — Partial. Reproduced.**

`WorkflowContext.cs:925–946,950–954`

Change a saved group from `[A<int>, B<long>]` to `[B<int>, A<long>]`.

The address set is unchanged. The ordered type list is still `int,long`. Both checks pass, although each address now has a different declared type.

A compatible saved payload can be interpreted under the wrong contract.

**Smallest fix:** Digest each member's event name, correlation ID and payload type together, using a defined canonical ordering.

### 17. Medium — Newest-version selection can break the promised result type

**Engine 21 — Partial.**

`WorkflowDefinition.cs:155–183`  
`WorkflowActivationHandler.cs:88`  
`WorkflowContext.cs:1125–1130,1251–1259`  
`WorkflowClient.cs:80–87`

The new selection correctly resolves the newest registered workflow by name and validates the input.

However, registration allows two versions of the same name to have different result types. A parent requesting a v1 string result can now start a compatible-input v2 child returning an integer. The child completes successfully, but the parent attempts to deserialize the integer as a string. A continuation can produce the same failure for the original client.

**Smallest fix:** Validate result-contract compatibility before creating a child or successor. Reject incompatible upgrades unless an explicit result conversion exists.

### 18. High — A posted callback fault can arrive after successful settlement

**Edges 1 — Partial. Reproduced.**

`HandlerPump.cs:85–105`  
`WorkflowContext.cs:185–206,238–245`

The pump now catches a throwing callback and keeps running. The original `Post` followed by `Task.Yield` case faults correctly.

If the handler posts the throwing callback and returns a completed task immediately, the runner can read a successful outcome before the pump processes the callback. `Complete()` closes the writer but does not await the reader.

In 100 trials, only 28 invocations returned `Faulted`. The remaining 72 returned success.

**Smallest fix:** Keep the pump task and establish a completion barrier for previously queued callbacks before selecting the final invocation outcome.

### 19. Medium — Dependency edges after a crash remain approximate

**Edges 7 — Partial, intentionally deferred.**

`WorkflowContext.cs:122–146,463–465,695–699`

The parked-retry improvement is correct. Its retry wait retains the first call's dependencies.

For a new operation after a crash, the global delivery frontier still permits a slow sibling's saved result to become a dependency that live execution would never have recorded.

The revised §19.8 explicitly documents this limitation. It remains relevant because replay validation now relies on those edges.

**Smallest fix:** Associate prerequisites with the continuation that actually observed them. Keep approximate diagnostic edges separate from hard replay requirements.

### 20. Medium — The harness can retain abandoned waits and misdeliver cleanup signals

**New harness parity gap.**

`src/Runwick.Testing/MemoryWorkflowStore.cs:288–295,457–460,602–623,683–686`

The production providers now retire open waits on abandonment. The in-memory implementation leaves them open.

A workflow waits for `approval`, is cancelled, and its cleanup waits on the same address. An incoming signal can resolve the earlier normal-handler wait first, leaving cleanup waiting for another delivery.

The new cleanup decorator makes this discrepancy particularly visible.

**Smallest fix:** Retire open waits when the memory store first latches abandonment. Apply the same deadline check during park as the production providers.

### 21. Medium — The harness still accepts duplicate messages across continuation

**New harness parity gap.**

`src/Runwick.Testing/MemoryWorkflowStore.cs:562–571,596–599`

The production stores now preserve message-ID deduplication across a continuation chain. The memory store moves only unconsumed inbox messages and checks duplicates only in the current run's inbox.

Consume message `m1`, continue as new, then resend `m1` to the successor. The helper accepts it again even though production should report `Duplicate`.

**Smallest fix:** Carry the chain's deduplication identities into the successor, including consumed messages.

## Earlier findings correctly fixed

These findings are complete for their originally reported sequences. No further change is required for those sequences.

| Earlier item | Severity | Evidence and verified behavior |
|---|---|---|
| Engine 1 | High | `../Management/ManagementSession.cs:904,1124–1127`. Generic dispatch refuses both activation and start-intent jobs before dispatching. |
| Engine 2 | High | `WorkflowContext.cs:644–657`. A retry containing exception text followed by success leaves no retry reason in the attempt's error code. |
| Engine 6 | Medium | `WorkflowControl.cs:77–100`. A failed telemetry lookup after a committed rerun is caught and the original reply survives. |
| Engine 8 | High | `WorkflowContext.cs:269–281`. A successful return with an ignored unanswered wait parks. Reproduced. |
| Engine 9 | High | `WorkflowActivationHandler.cs:226–247`. An unrelated cancellation exception exhausts the execution budget, while a permanent handler failure settles immediately. |
| Engine 11 | High | `WorkflowActivationHandler.cs:91–98`, PostgreSQL `PgWorkflowStore.cs:297–303`, SQLite `SqliteWorkflowStore.cs:258–264`, Redis `RedisWorkflowStore.cs:691–697`. An already-due claim latches timeout before ordinary handler execution. |
| Engine 14 | High | `WorkflowContext.cs:502–510`. A fresh permanent step failure beside an indefinite wait sets attention before the drain completes. Reproduced. |
| Engine 15 | High | `WorkflowContext.cs:540–553,692–700`. A crash between saving retry attempts and parking retains the due instant for the unchanged step. Reproduced. |
| Engine 16 | High | `WorkflowContext.cs:1155–1171`. Undo identities and occurrences are scoped to the target and generation. Two same-named refunds produced different step IDs in my probe. See finding 14 for the separate marker problem. |
| Engine 18 | High | `WorkflowActivationHandler.cs:158–163`. Cleanup continuation settles failed cleanup under the original abandonment reason instead of reloading forever. |
| Engine 22 | Medium | `../../Runwick.Testing/WorkflowHarness.cs:121–137`, `MemoryWorkflowStore.cs:120–126`. Public time advancement can reach a running handler's deadline without waiting for that handler to finish first. |
| Engine 23 | Medium | `../../Runwick.Testing/WorkflowHarness.cs:490–499,573–589,593–626`. Cleanup receives the harness decorator, including fakes, crash hooks and its separate wait namespace. |
| Engine 24 | Medium | `../../Runwick.Testing/WorkflowHarness.cs:358–370`. `DoNotWrapExceptions` lets synchronous permanent child-job failures reach the permanent-failure catch. |
| Edges 2 | High | `HandlerPump.cs:25–62`. Synchronous cancellation dispatch runs the registration and releases a body waiting for it. Reproduced. |
| Edges 6 | High | `WorkflowContext.cs:450–456,1121–1124`. Saved step and child failures set attention before asynchronous delivery. The saved-step race reproduced the correct outcome. |
| Edges 8 | Medium | `WorkflowActivationHandler.cs:116–125`, `WorkflowContext.cs:1169–1171`. Both compensation callbacks ran on the handler pump in my probe. |
| Edges 9 | Medium | `../Management/WorkflowAnalyzer.cs:219–249`. The critical-path traversal now follows dependencies through zero-duration operations using a visited set. |

## Other explicitly deferred claims

I checked the additional deferrals in the brief where they intersect the engine's behavior.

| Item | Status | Evidence and smallest fix |
|---|---|---|
| Redis 14 — Medium | Deferred | `RedisWorkflowStore.Management.cs:327–346,359–384`. Cell discovery and count chunks still use separate reads. A state change between them can omit or double-count a run. Validate an index revision across the reads. |
| Redis 17 — Medium | Partial | `RedisWorkflowStore.Control.cs:504,521–550`. Queue filtering was added, but candidate discovery still stops at 5,000. A visible match at 5,001 disappears. Continue paging or report an exhausted query budget. |
| Unbounded claim loads — High | Deferred | Confirmed in finding 7. The dependency cap does not bound result materialization. |
| Exact management signal binding — High | Deferred | `../Management/ManagementSession.Workflows.cs:866–873`, `IWorkflowStore.cs:236–237`, `src/Runwick.Dashboard/Pages/WorkflowPages.cs:297–309`. The displayed wait can resolve after validation and before signal delivery. Pass the expected wait ID and revision into the atomic signal transition. |

## Verification and release recommendation

The most useful regression tests to add next are:

1. Compensatable caller transaction with a commit-time rollback and an existing pending row.
2. Parallel ordinary fault and unresolved commit on the final execution.
3. `A → C` alongside unfinished B across a crash.
4. Removed approval followed by child dispatch, plus a removed wait after a 16-way join.
5. Cancellation with 40 compensatable bodies, asserting both body entries and pending records.
6. Compensation followed by operator retry, and a fork inheriting a pending effect.
7. A throwing posted callback immediately followed by synchronous handler return.

`git diff --check` passed for the scoped changes. The working tree remained clean. I made no file edits and did not execute the full provider integration suites.

**The transaction verification, replay admission, cancellation and pending-effect handling defects are release blockers.**