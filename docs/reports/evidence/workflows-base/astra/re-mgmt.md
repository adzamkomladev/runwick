**I would block release.** The fixes close several serious access defects, but introduce a cross-queue fork authorization regression and leave important operator and transaction safety gaps.

I reviewed `2e9ba984 → 570a00a6`, the updated spec 24, the earlier reports and the regression tests. Of the 17 original management findings, **12 are complete, 5 are partial and none are entirely missing**. Engine finding 1 and SQLite finding 15 are included in those counts.

This was a read-only source review. I verified the dashboard bundle’s source hash and checked the scoped diff for whitespace errors. I did not run the test suites or edit files.

All paths below are relative to `src/`. Confidence is **high** unless marked otherwise.

## Standards — new and remaining access defects

### 1. High — Fork checks Start on the wrong queue

`Runwick/Management/ManagementSession.Workflows.cs:39–47,643–646,926–929`  
`Runwick.Postgres/Store/PgWorkflowStore.Control.cs:245`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.Control.cs:244`  
`Runwick.Redis/Store/RedisWorkflowStore.Control.cs:264`

An operator has Read and Fork on A and Start only on B. The management host uses B as its activation queue. Preview and execution authorize B. All three stores then overwrite the proposed queue with the source run’s queue, A.

The operator can consequently create a run on A without Start on A. This is a new permission regression against §17.1.

**Smallest fix:** Remove the three source-queue overrides. Reject a fork when the host has no usable activation queue. Test both directions of the mixed-queue grant case and assert the resulting run’s actual queue.

### 2. High — Analysis still discloses hidden child IDs

`Runwick/Management/WorkflowAnalyzer.cs:104,184,188–212`  
`Runwick/Management/ManagementSession.Workflows.cs:544–571`

A caller can read the parent but cannot read its child job or workflow. The new analysis code correctly avoids loading the hidden workflow’s history. The analyzer nevertheless places the child ID in the blocked interval’s `RecordId`. Critical paths, delays and ties can expose it.

This predates the fix and remains reachable independently of the repaired rerun preview.

**Smallest fix:** Use the parent wait ID for inaccessible child intervals. Resolve child visibility in a bounded batch before constructing public analysis records, including ties.

### 3. Medium — A source run’s history and audit can disclose a hidden replacement

`Runwick/Management/ManagementSession.Workflows.cs:459–463`  
`Runwick/Management/ManagementSession.cs:198–202,603–606`

An administrator edits and reruns a workflow from A on a host using B. Another operator can read A only. The source’s history returns `newRunId`, and its audit row also passes that field through the details allowlist. Both reveal the identity of the replacement on B.

The newly scoped audit predicate checks the source row correctly. It does not check the related run.

**Smallest fix:** Resolve related run IDs against the reader’s workflow queues and omit inaccessible IDs from history and audit projections. Keep the durable records intact.

### 4. Medium — Child preview authorization adds unbounded store calls

`Runwick/Management/ManagementSession.Workflows.cs:604–627`

A workflow has thousands of child jobs after the selected checkpoint. A caller with Jobs.Read requests a rerun preview. The session performs a separate `QueueOfAsync` for every child absent from the visible workflow set. Duplicate IDs also repeat the lookup.

The preview can monopolize the management request for thousands of round trips.

**Smallest fix:** Preserve the child kind in the cut plan, deduplicate IDs, and batch visible job and workflow lookups under a common query budget.

## Spec — new correctness and merge defects

### 5. High — A pending step can falsely prove that a caller transaction committed

`Runwick/Workflows/WorkflowContext.cs:558–563,633–637,670–679`  
`Runwick.Postgres/Store/PgWorkflowStore.Steps.cs:67–87,112–116`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.Steps.cs:49–69,73–74`

A compensatable caller-transaction step saves its new `pending` row before executing its body. The body writes business data, but the transaction rolls back following an ambiguous commit error.

The recovery query checks only whether the step row exists. The earlier pending row satisfies that query. The engine sets `step.Saved`, returns the body’s result and can continue as though the business write committed.

This is an interaction between the engine’s new pending markers and the stores’ ambiguous-commit recovery.

**Smallest fix:** Require the matching successful checkpoint, including the expected generation and attempt, in both recovery reads. A pending row alone proves nothing about the transaction outcome.

### 6. High — Fork can repeat an unresolved compensatable effect

`Runwick.Postgres/Store/PgWorkflowStore.Control.cs:256–262`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.Control.cs:255–261`  
`Runwick.Redis/Store/RedisWorkflowStore.Control.cs:276–279`  
`Runwick/Workflows/WorkflowContext.cs:450–465,539`

A parallel workflow starts compensatable step A, which records `pending`, and step B finishes. A may already have performed its external effect. An operator forks at B while A remains pending.

The fork copies A as an inherited step. Replay executes pending steps again, and the fork’s new run ID gives A a different external idempotency key. The effect can happen twice despite the preview describing A as inherited.

**Smallest fix:** Block cuts that would inherit unresolved pending steps until their outcomes are reconciled. Use the same blocker in preview and execution.

**Confidence:** Medium-high. The copy and replay paths are explicit. I did not reproduce the concurrent sequence.

### 7. Medium — Bulk retry preview multiplies full-history reads

`Runwick/Management/ManagementSession.Workflows.cs:685–719`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.Management.cs:102–153`  
`Runwick.Redis/Store/RedisWorkflowStore.Management.cs:428–467`

A valid bulk preview contains 200 retry items for the same large run. The summary query deduplicates the run IDs. The subsequent loop reads the full run separately for every item, including stale items, merely to discover the failed step.

These reads load results, attempts, inbox payloads and history.

**Smallest fix:** Query at most two failed ordinary step IDs per distinct, authorized, current run. Reuse that result across duplicate items and skip stale items.

### 8. Medium — Fork preview omits earlier waits and effects that will repeat

`Runwick/Management/ManagementSession.Workflows.cs:584–598`  
`Runwick.Postgres/Store/PgWorkflowStore.Control.cs:454–460,472`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.Control.cs:444–450`  
`Runwick.Redis/Store/RedisWorkflowStore.Control.cs:450–456`

A workflow receives approval, runs a child job and then completes step B. The operator previews a fork at B. The preview includes only waits created after B finished. The new fork implementation copies no waits, so the approval and child job can both be encountered again.

Removing the in-place blockers fixes admission but leaves the impact preview inaccurate.

**Smallest fix:** Pass the action through to the store planner. For forks, calculate fresh input and affected children from all waits the fork must encounter again.

### 9. Low — Dashboard bulk preview exceeds its documented cap

`Runwick.Dashboard/Pages/WorkflowPages.cs:75–76,112–119`

A dashboard POST previews 101 items successfully because the session now accepts 200. Submitting the same selection fails the dashboard’s 100-item execution limit. The ordinary UI disables selections above 100, but the endpoint remains inconsistent.

**Smallest fix:** Apply the existing dashboard limit to bulk preview too.

## Re-check of all original findings

The severity column records the original finding’s severity. For complete fixes, no further implementation change is needed for the reported sequence.

### Access and disclosure

| Original finding | Severity | Verdict | Evidence and result |
|---|---|---|---|
| 1. Start-intent dispatch and payload disclosure, including engine 1 | High | **Complete** | `ManagementSession.cs:864–868,905,928,1124`. Generic dispatch, reveal and controls refuse both workflow job names. Internal producers remain available. |
| 2. Activation attempt errors | High | **Complete** | `ManagementSession.cs:225–234,864–868`, `SqliteStore.Management.cs:96–103`. Attempt lookup returns the owning job’s name, so an error reveal can no longer skip the workflow check. |
| 3. Audit queue visibility, including SQLite 15 | High | **Complete** | `ManagementSession.cs:547,597–614`, `SqliteStore.Management.cs:229–250,327–330`, `PgStore.Management.cs:358–385`, `Redis/Lua/ops/mread.lua:18–22,362,418`. Hidden workflow rows are filtered before counting and paging. The cursor includes the queue scope. Related-ID disclosure is separate finding 3 above. |
| 4. Operator reasons in dashboard props | High | **Complete** | `OperationsPages.cs:215,224–225`, `WorkflowPages.cs:273`, `WorkflowRun.jsx:240–243`. Both audit projections remove the workflow reason before serialization. Stored reasons remain available through the authorized API. |
| 5. Bulk permission applied application-wide | High | **Complete** | `ManagementSession.Workflows.cs:698,924–925,1031–1032`. Bulk on A no longer authorizes an item on B during preview or execution. |
| 6. Edit-and-rerun destination authorization | High | **Complete** | `ManagementSession.Workflows.cs:643–646,926–929`, `WorkflowDefinition.cs:201–203`. Edit uses the authorized host queue. The extension of this rule to fork caused new finding 1. |
| 7. Hidden children in cut previews | High | **Complete** | `ManagementSession.Workflows.cs:596–627`. The reported hidden-child sequence now filters the returned IDs. The new per-child query cost is finding 4. |
| 8. Dashboard start without Read | Medium | **Complete** | `WorkflowPages.cs:85–99`. A caller with Start alone receives a denial before mutation, as §18.1 requires. |

### Commands and operator actions

| Original finding | Severity | Verdict | Evidence and result |
|---|---|---|---|
| 9. Signal bound to the displayed wait | High | **Partial** | `WorkflowPages.cs:298–309`, `ManagementSession.Workflows.cs:815–819,866–873`. Closed and retired dispositions are handled. Another signal can still resolve the selected wait between validation and insertion. Even without a race, a different correlation can route the message elsewhere. Validate wait ID, revision, full address and payload contract in the atomic transition. |
| 10. Lost start response | High | **Partial** | `Workflows.jsx:118–126,263`. An unchanged retry in the open dialog reuses its command ID. Closing and reopening after an unanswered request discards the ref and permits a duplicate start. Keep the unresolved submission identity outside the dialog until resolved or explicitly abandoned. |
| 11. Polling silently changes expected revision | High | **Complete** | `components/workflow.jsx:92–104,111–119,154–156`. A poll moving a non-preview dialog disables submission until the operator explicitly accepts the new position. Preview actions reload and clear acknowledgment. |
| 12. Default compensation submission | High | **Partial** | `components/workflow.jsx:110–112,129`, `ManagementSession.Workflows.cs:350,664–667`. One or all ordinary targets now submit correctly. Forks still offer inherited targets that the stores reject, pending effects are omitted, and completing a first batch hides compensation for remaining targets. Share store eligibility rules with preview and allow subsequent batches. |
| 13. Bulk retry missing step ID | Medium | **Complete** | `ManagementSession.Workflows.cs:705–719`, `Workflows.jsx:175–177`. A unique failed step is forwarded into execution. Ambiguous selections receive `step_required`. The added read cost is finding 7. |
| 14. Fork using in-place rerun preview | Medium | **Partial** | `ManagementSession.Workflows.cs:584–598`. The seven in-place blockers are removed correctly. The preview still overlooks earlier waits that a fork repeats. See finding 8. |
| 15. Attribute filtering after limit | Medium | **Partial** | `PgWorkflowStore.Control.cs:523–527`, `SqliteWorkflowStore.Control.cs:506–509`, `RedisWorkflowStore.Control.cs:521–550`. SQL filters before limiting. Redis still silently loses matches beyond its initial 5,000 candidates. |
| 16. Analysis exceeds 50 child reads | Medium | **Complete** | `ManagementSession.Workflows.cs:516–550`. Hidden and expired child IDs consume the 50-ID budget. Scoped summaries precede detail reads. The remaining ID disclosure is finding 2. |
| 17. Step cursors cross generations | Medium | **Partial** | `ManagementSession.Workflows.cs:405–414`, `WorkflowRun.jsx:71–76`, `DashboardRequest.cs:94–97`. The API refuses the old cursor. A rerun between the separate run and steps reads can still append generation-two rows to generation one. Return the generation with the steps page and replace before merging when it differs. |
| 18. Workflow bulk limit | Medium | **Complete** | `ManagementSession.Workflows.cs:725–735`, `ManagementEndpoints.Workflows.cs:78–84`, `CliCommands.Workflows.cs:217`, `WorkflowPages.cs:113`. Workflow management accepts 200, while CLI and dashboard execution retain 100. |

**Count correction:** The earlier management report’s summary says 17 findings, but its tables contain **18** — eight access findings and ten command findings. The item-by-item result above is **12 complete and 6 partial**.

## Deferred items and merge verification

| Item | Severity | Result |
|---|---|---|
| Engine 7 — wait metrics | Medium | **Still deferred.** `WorkflowTelemetry.cs:49–54` still matches timestamps. Equal-time resolutions can be counted twice, and delayed resumes can miss a wait. Return the exact resolved wait IDs with the fresh claim. |
| Edges 7 — dependencies after crashes | Medium | **Partial, as documented.** `WorkflowContext.cs:122–145,464,697` preserves parked-retry dependencies. Newly recorded work after replay can still acquire extra dependencies from results delivered earlier on replay. Persist the original continuation dependencies where exact reconstruction is required. |
| Redis 14 — exact counts | Medium | **Still deferred.** `RedisWorkflowStore.Management.cs:327–346,359–369` reads cell membership and counts separately. A run moving between those reads can disappear or count twice. Validate a common index revision and retry within budget. |
| Redis 17 — incomplete lookup | Medium | **Still deferred.** `RedisWorkflowStore.Control.cs:504,521–550`. Five thousand hidden first-attribute matches suppress visible candidate 5,001. Page within budget, recheck all attributes together, and return a budget error when completeness cannot be established. |
| Full step loads at claim | High | **Still deferred.** `PgWorkflowStore.cs:357–385`, `SqliteWorkflowStore.cs:317–342`, `RedisWorkflowStore.cs:644,757–760`. Large runs still materialize the complete step and inbox history during claim. Load bounded metadata first and fetch required values incrementally. |
| Exact management signal binding | High | **Still deferred.** The limitation is accurately disclosed in §18.10. Original finding 9 also identifies the separate correlation mismatch. |

The merged exception handling itself is correct for the ordinary unresolved-commit path. `WorkflowContext.cs:633–637,710–713,243–245` propagates `StoreOutcomeUnknownException` as an activation fault. `WorkflowActivationHandler.cs:222–247` rethrows it even on the final execution while retaining immediate settlement for permanent handler failures. **New finding 5 occurs before that protection**, when the recovery query incorrectly declares a pending checkpoint committed.

I found no additional missing antiforgery check or independent CLI-specific defect in the reviewed paths.

**Release priorities:** Fix cross-queue fork authorization, pending-checkpoint commit resolution, unresolved-effect inheritance and hidden child disclosure first. Add regression tests covering actual cross-queue fork execution on all three providers, ambiguous commit with a pre-existing pending row, and a rerun between the dashboard’s two pagination reads.