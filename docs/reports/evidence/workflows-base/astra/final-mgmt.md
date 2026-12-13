# Final review — management, access and dashboard

**Verdict: Block the base handoff to P0–P3.** Round 2 resolves the reported cross-queue fork defect and most of the previous management findings. Batch D introduces serious retention and pagination regressions. Operator signals also remain unreliable in cases that require no concurrent writer.

I reviewed `570a00a6 → 779498f9`, spec 24, the previous management report, the relevant provider implementations and regression tests.

This was a read-only source review. The dashboard source hash matches the committed hash, and the scoped `git diff --check` passes. I did not run the test suites or modify files.

Paths below are relative to `src/` unless otherwise indicated. Confidence is **high** unless marked otherwise.

## 1. Re-check of the nine findings in re-mgmt.md

**Seven fixed, two partial, none missing.** The assessment follows the revised specification. Separate regressions appear below.

| # | Severity | Verdict | Evidence and result |
|---|---|---|---|
| 1 | High | **Fixed** | `ManagementSession.Workflows.cs:39–59,694–698,1006–1010`. Fork checks Start on the destination queue. PostgreSQL, SQLite and Redis preserve that queue at `PgWorkflowStore.Control.cs:248`, `SqliteWorkflowStore.Control.cs:247` and `RedisWorkflowStore.Control.cs:267`. A host without an activation queue refuses the command. |
| 2 | High | **Fixed** | `ManagementSession.Workflows.cs:563–609`, `WorkflowAnalyzer.cs:108–112,196–209`. An inaccessible child is represented by its wait ID, including during recursive analysis. The internal child reference remains separate from the public record ID. |
| 3 | Medium | **Fixed** | `ManagementSession.Workflows.cs:495–499`, `ManagementSession.cs:603–617`. History and audit resolve replacement IDs against the reader’s queues before returning them. |
| 4 | Medium | **Fixed** | `ManagementSession.Workflows.cs:651–679`. Child kinds are preserved, IDs deduplicated and scoped job lookups capped at 100. The remaining sequential calls are an explicitly documented performance limitation. |
| 5 | High | **Partial** | `PgWorkflowStore.Steps.cs:118–123`, `SqliteWorkflowStore.Steps.cs:100–102`. A pending row can no longer prove commitment. Recovery checks success and the attempt number, but does not bind the proof to the original activation or generation. See finding F below. |
| 6 | High | **Fixed** | `PgWorkflowStore.Control.cs:458–463`, `SqliteWorkflowStore.Control.cs:447–450`, `RedisWorkflowStore.Control.cs:455–458`. A pending step before the selected cut blocks preview and execution. |
| 7 | Medium | **Partial** | `ManagementSession.Workflows.cs:754–785`. Duplicate retry items share one read and stale revisions skip it. Every distinct eligible run still loads its entire history. A stale expected generation alone is also missed. See finding G. |
| 8 | Medium | **Fixed** | `ManagementSession.Workflows.cs:641–646`, `PgWorkflowStore.Control.cs:465–473`, `SqliteWorkflowStore.Control.cs:453`, `RedisWorkflowStore.Control.cs:460–468`. Fork previews now account for earlier waits and children. |
| 9 | Low | **Fixed** | `Runwick.Dashboard/Pages/WorkflowPages.cs:76–82,119–123`. Preview and execution enforce the same 100-item limit. `tests/Runwick.Dashboard.Tests/WorkflowPageTests.cs:302–303` covers the boundary. |

The mixed-queue execution test at `tests/Runwick.Harness/Workflows/WorkflowManagementTests.cs:426–470` is particularly useful. It checks the resulting run’s actual queue.

## 2. Standards — remaining management and access defects

### A. High — Both HTTP signal routes discard `waitId`

`Runwick.AspNetCore/ManagementEndpoints.Workflows.cs:64–65,91–96,147–160`  
`Runwick/Management/ManagementSession.Workflows.cs:888–900`

The session accepts the optional wait ID introduced in Round 2. The HTTP request model and mapping omit it.

1. A workflow waits for `approval` with correlation `A`.
2. An operator posts the displayed wait ID with correlation `B`.
3. The HTTP adapter discards the wait ID.
4. The session treats the request as an ordinary signal and can buffer it for B.

Spec 24 §17.4 requires `409 stale_wait` for this request. The regression test at `WorkflowManagementTests.cs:617–630` calls the session directly, so it misses the HTTP failure.

**Smallest fix:** Add `WaitId` to `SignalBody` and forward it through `SignalAsync`. Test both HTTP routes and assert that rejected requests leave the inbox unchanged.

### B. High — Signal validation can use another member’s payload contract

`Runwick/Management/ManagementSession.Workflows.cs:893–909`  
`Runwick/Workflows/WorkflowContext.cs:1039–1048,1131–1135`

The new wait check compares the complete address. The subsequent payload check searches by event name alone.

A group can contain `decision/A` expecting a string and `decision/B` expecting an integer. The engine allows these distinct addresses and records their individual types. A signal correctly naming B can nevertheless be validated against A.

A valid integer can be rejected, or a string can be accepted and subsequently fail deserialization during replay.

**Smallest fix:** Resolve the matching open wait once using its full address and optional wait ID. Validate against that row’s `EventType`. Add a group test with equal event names and different correlations and types.

### C. High — The dashboard can signal the wrong group member

`Runwick.Dashboard/ClientApp/pages/WorkflowRun.jsx:191–198,248`  
`Runwick.Dashboard/ClientApp/components/workflow.jsx:83–85,116–124,185–187`

A workflow has two open members, `approve` and `reject`. The operator clicks **Send signal** beside `reject`.

The button passes only the action name. The dialog initializes its selection from the first event, which can be `approve`. Submission then sends the first member’s valid wait ID and event name.

The operator can correct the selection manually, but the row-specific button should preserve the selected target.

**Smallest fix:** Pass the clicked wait ID into `ActionDialog` and initialize the selection from it. Test clicking the second member.

### D. Medium — A successful signal can be reported as rejected after a lost response

`Runwick.Dashboard/Pages/WorkflowPages.cs:304–315`  
`Runwick.Dashboard/ClientApp/lib.jsx:139–166`

A signal wakes a workflow and advances its revision. Its response is lost. The dashboard resends the original command ID and body.

The dashboard checks the old revision before the session can recognize the stored message. It returns `stale_wait`, and the UI presents the command as unapplied.

**Smallest fix:** Resolve an existing message ID before rejecting a stale revision. Keep the revision check for new messages. Define the successful replay response consistently for a run that has since closed.

### E. Low — Compensation eligibility uses duplicated string keys

`Runwick/Management/ManagementSession.Workflows.cs:718–722`

The session constructs undo identities in two separate expressions from the step ID and generation. A future formatting change could cause already compensated targets to reappear.

**Smallest fix:** Use a typed `(stepId, generation)` tuple for membership checks.

This is a maintainability judgment. I found no observed failure in the current formatting.

## 3. Spec — retention, bounded reads and replay

### F. High — An ambiguous commit can still be attributed to the wrong activation

`Runwick.Postgres/Store/PgWorkflowStore.Steps.cs:67–87,118–123`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.Steps.cs:63–84,100–102`  
`Runwick/Workflows/WorkflowContext.cs:692–720`

The original pending-row false positive is fixed. A narrower ambiguity remains.

1. Activation A loses the outcome of its first transaction attempt, which rolled back.
2. A stalls before its recovery read.
3. Its lease expires. Activation B takes ownership and successfully executes the same step as attempt 1.
4. A resumes. Its recovery query finds B’s successful checkpoint and treats A’s transaction as committed.

A can return its own computed result even though B committed a different result. Subsequent fenced writes offer protection, but the recovery proof itself is incorrect.

**Smallest fix:** Check the original owner while holding the recovery lock and reject lost ownership before accepting the checkpoint. Bind the proof to its execution generation as well.

**Confidence:** Medium-high. The recovery predicate is explicit. I did not reproduce the lease-loss interleaving.

### G. Medium — Bulk retry previews still perform expensive full-history reads

`Runwick/Management/ManagementSession.Workflows.cs:770–785`  
`Runwick.Postgres/Store/PgWorkflowStore.Management.cs:104–158`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.Management.cs:147–168`  
`Runwick.Redis/Store/RedisWorkflowStore.Management.cs:515–552`

A preview with 200 distinct current runs in `needs_attention` can still load 200 complete histories, including step results, inbox messages and attempts, to find one failed step per run.

An item supplying the current revision but an obsolete expected generation also passes the preview’s stale check. Execution subsequently rejects it.

**Smallest fix:** Check both supplied expectations first. Query at most two failed ordinary step IDs per distinct eligible run, preferably together in one provider query.

### H. High — Chunked expiry allows a rerun of an already expired workflow

`Runwick/Management/ManagementSession.Workflows.cs:325–363,694–705,1006–1034`  
`Runwick.Postgres/Store/PgStore.Retention.cs:293–300`  
`Runwick.Sqlite/Store/SqliteStore.Retention.cs:247–256,286–299`  
`Runwick.Redis/Store/RedisWorkflowStore.Management.cs:671–705`

**This is a new release blocker on all three providers.**

1. An operator previews a rerun of a completed workflow.
2. Cleanup marks the run expired, clears its input and exhausts its batch budget. Some steps remain physically present.
3. The operator submits the previously previewed revision and generation.
4. The control implementation finds the remaining step and admits the rerun.
5. The resulting activation has empty input and a run still marked for deletion.

The relevant decisions are at `PgWorkflowStore.Control.cs:78–88,195–224`, `SqliteWorkflowStore.Control.cs:73–83,190–224` and `RedisWorkflowStore.Control.cs:102–111,207–247`. None checks detail expiry.

The existing test at `WorkflowManagementTests.cs:704–713` establishes precisely the intermediate state needed for this failure.

The same window affects compensation and fork planning. Fork can reach input digest calculation with cleared input. The management detail projection also continues to report remaining step counts and activity during the purge.

**Smallest fix:** Refuse detail-dependent commands inside each store’s locked or guarded decision, after receipt replay. Suppress their previews and action buttons once marked. Return retained run metadata without loading or projecting the remaining detail.

Extend the existing chunk test to submit rerun, fork and compensation between the first and second batches.

### I. High — Redis cleanup deletes retained workflow attributes

`Runwick.Redis/Store/RedisWorkflowStore.Management.cs:539,745–748,814–860`  
`Runwick.Redis/Store/RedisWorkflowStore.Control.cs:555–566`

Spec 24 §17.6 explicitly retains attributes after detail expiry.

The new `DetailParts` string is `"stwiaxhvrcb"`. It includes `a`, the attributes hash. The previous cleanup implementation excluded that hash.

After a run expires, the purge deletes its attributes. Attribute lookup still encounters its index entry, rechecks the now-empty attributes hash and silently excludes the run.

This is permanent metadata loss and breaks lookup parity with SQL.

**Smallest fix:** Remove `a` from `DetailParts`. Test that both direct detail reads and attribute lookup retain the same attributes after every cleanup batch.

### J. High — Redis can finish a purge with records still present

`Runwick.Redis/Store/RedisWorkflowStore.Management.cs:823–830,869–874`

Each chunk starts `HSCAN` at cursor zero. An empty returned page immediately ends processing of that hash. The returned cursor is ignored.

After earlier deletions leave a sparse hash, Redis may return an empty page with a nonzero continuation cursor. The cleanup can subsequently remove the run from the purge set while result or inbox records remain.

Redis explicitly permits empty intermediate scan pages in its [SCAN family guarantees](https://redis.io/docs/latest/commands/scan/).

**Smallest fix:** Follow the returned cursor through empty pages until it reaches zero. Verify the relevant hashes are empty before removing the purge marker.

### K. Medium — Generation-bound pagination still mixes snapshots

`Runwick/Management/ManagementSession.Workflows.cs:424–451`  
`Runwick.Postgres/Store/PgWorkflowStore.Management.cs:168–190`  
`Runwick.Redis/Store/RedisWorkflowStore.Management.cs:462–489`  
`Runwick.Dashboard/ClientApp/pages/WorkflowRun.jsx:67–77`

The generation check now depends on the provider returning a consistent head and page.

Redis reads them in separate scripts. PostgreSQL performs separate statements in the ordinary transaction at `PgWorkflowStore.cs:32–42`. SQLite uses a reader transaction and avoids this particular issue.

A rerun between the head and records reads can return generation-two steps with a generation-one head. The session accepts the old cursor because the head still matches.

There is an additional dashboard problem. The fallback first page is a merge prop. Inertia can append it before `onSuccess` requests a corrective reload. If that reload fails, mixed rows remain. Even a successful corrective reload omits `run`.

**Smallest fix:** Read the head and records from one consistent snapshot, or validate the generation again before returning. Include generation in the steps response and replace the page before merging when it changes or the cursor is refused.

### L. High — Read-ahead can retain nearly the entire workflow history

`Runwick/Workflows/WorkflowContext.cs:594–652`  
`Runwick/Workflows/WorkflowDefinition.cs:241–245`

Each provider request contains at most 16 step results. The activation’s `_values` cache has no corresponding limit.

Consider a saved history of 10,000 keyed steps. Valid reordered replay first requests steps 1, 17, 33 and so on, then returns for the remaining steps. Each initial request caches 15 additional results.

Up to 9,375 prefetched results can accumulate before consumption. At the permitted result size, that approaches **2.29 GiB** of cached payloads in one activation. Parallel requests can also issue overlapping reads before earlier results enter the cache.

The serial regression fixture at `tests/Runwick.Harness/Workflows/BoundedReads.cs:15–28` does not exercise this ordering.

**Smallest fix:** Bound the cache by bytes or by a small number of pages, evict unused prefetched entries and coordinate outstanding reads. Test reordered keyed replay and parallel fan-out.

**Confidence:** High for the unbounded accumulation. The memory estimate is calculated from the configured limits.

### M. Medium — The dashboard and management reads still load complete histories

`Runwick/Management/ManagementSession.Workflows.cs:112–134,325–341,466–474,888–890`  
`Runwick.Dashboard/Pages/WorkflowPages.cs:274–279`  
`Runwick.Dashboard/ClientApp/pages/WorkflowRun.jsx:132–134`

The new steps and history endpoints avoid materializing all result values on the normal SQL page path. However, the dashboard also requests `run` on its five-second poll. That request still loads the entire workflow, including results, attempts, superseded records and inbox payloads.

Opening a single step and validating a management signal have the same issue.

Consequently, a large run can remain expensive to monitor even after the paging improvement. Expired runs undergoing chunked cleanup can also incur this cost before the session notices their expiry.

**Smallest fix:** Introduce a metadata-only detail read for summaries, counts, open waits and allowed actions. Fetch individual step detail or the matching signal contract separately.

### N. Medium — New history read paths bypass existing telemetry

`Runwick/Management/ManagementSession.Workflows.cs:116–128,435–445,491–494`  
`Runwick/Workflows/WorkflowContext.cs:619–635,1097–1106`  
`Runwick/Workflows/WorkflowTelemetry.cs:165–183`

The new steps and history reads bypass the management `RunAsync` instrumentation. Deferred value reads similarly bypass the activation history metrics.

A replay can fetch substantial result data while the history-size metric records only its metadata claim. A client reading paged history directly produces no management history-read observations.

This undermines the WF22 measurements and the instrumentation described in `docs/spec/18-telemetry.md:165–166`.

**Smallest fix:** Instrument the paged reads and deferred value fetches with the existing bounded reader and result labels, counting the bytes actually returned by each read.

## 4. Original management findings

The earlier report contains 18 original findings. My current assessment is **16 fixed and two partial** for their originally reported sequences.

| Original items | Severity | Verdict | Evidence |
|---|---|---|---|
| 1–2. Internal workflow jobs and activation errors | High | Fixed | `ManagementSession.cs:225–234,872,911,935,1131` |
| 3–4. Audit visibility and dashboard reasons | High | Fixed | `ManagementSession.cs:547,597–621`, `OperationsPages.cs:215,224–225`, `WorkflowPages.cs:280` |
| 5–7. Bulk grants, destination authorization and hidden children | High | Fixed | `ManagementSession.Workflows.cs:43–59,651–679,763–768,1005–1010` |
| 8. Dashboard start without Read | Medium | Fixed | `WorkflowPages.cs:89–108` |
| 9. Signal bound to the displayed wait | High | **Partial** | Findings A–D and the deferred atomic binding race. |
| 10. Lost start response | High | Fixed | `Workflows.jsx:117–126,209,264`. The identity survives dialog reopening on the same page. |
| 11. Polling silently changes expected revision | High | Fixed | `components/workflow.jsx:91–104,111–119` |
| 12. Default compensation submission | High | Fixed | `ManagementSession.Workflows.cs:363,714–738`, `components/workflow.jsx:110–112,129`. Pending, inherited and already-undone targets are handled, and later batches remain available. |
| 13. Bulk retry missing step ID | Medium | Fixed | `ManagementSession.Workflows.cs:772–792`, `Workflows.jsx:175–177`. Finding G concerns the remaining cost and stale-generation handling. |
| 14. Fork using in-place preview | Medium | Fixed | `ManagementSession.Workflows.cs:641–646` and all three store planners. |
| 15. Attribute filtering after limit | Medium | Fixed | `RedisWorkflowStore.Control.cs:533–571`. Exhausting the candidate budget now returns a budget error. Finding I is a separate retention regression. |
| 16. Analysis exceeds 50 children | Medium | Fixed | `ManagementSession.Workflows.cs:553,564–609` |
| 17. Step cursors cross generations | Medium | **Partial** | Finding K. |
| 18. Workflow bulk limit | Medium | Fixed | `ManagementSession.cs:194`, `ManagementSession.Workflows.cs:799–805`, `CliCommands.Workflows.cs:217`, `WorkflowPages.cs:76–82,119–123` |

I found no additional independent CLI-specific defect. The CLI signal syntax matches `docs/spec/19-cli.md:100`.

## 5. On-demand reads and deferred items

The ordinary deferred-value failure handling looks sound. PostgreSQL locks the owner row, SQLite checks ownership in its reader snapshot, and Redis checks ownership again after resolving a consumed message. A requested deferred value that is absent faults the activation at `WorkflowContext.cs:621–640,1101–1111`.

The wait-duration correction at `WorkflowTelemetry.cs:49–55` now uses the explicit set of waking wait IDs. The earlier timestamp-matching defect is fixed.

Redis exact cell counts also use the registry and counts from one script at `RedisWorkflowStore.Management.cs:350–378`.

### Engine item 10, case b — accepting reordered saved operations

**I accept the rejection of this finding under the revised contract.**

`docs/spec/24-workflows.md:85–88` explicitly defines replay identity through operation identity, digest and skipped-history checks. Parallel continuations can resume in a different order when their results are already saved. Comparing raw replay order with original completion order would reject valid unchanged workflows.

The trade-off is real. Reversing two saved serial operations can now succeed. This should remain an explicit compatibility limitation. It does not excuse skipping a prerequisite before a new effect.

The accepted reordering also makes finding L a supported replay scenario that needs testing.

### Deliberately deferred work

| Item | Severity | Release assessment |
|---|---|---|
| Dependency edges after a crash | Medium | `WorkflowContext.cs:125–155`, spec 24 §19.8. A replayed sibling can add an approximate dependency to new work. **Known gap**, provided the approximation cannot authorize new effects after skipped prerequisites. |
| Frontier CPU cost | Medium | `WorkflowContext.cs:143–148,164–175`. Repeated scans grow with fan-out. **Qualification gate under WF22.** Measure maximum supported fan-out and index membership/removal if budgets fail. |
| SQLite revision-4 job seed | Medium | `tests/Runwick.Sqlite.Tests/SqliteWorkflowTests.cs:323–358`. The fixture now preserves a receipt and audit sequence, but still seeds no ordinary job. **Release evidence missing under WF21.** Seed a pending job and verify it survives. |
| Rehearsal against a released binary | High | `tests/Runwick.Postgres.Tests/MigrationTests.cs:207–249`, `docs/plans/durable-workflows-test-plan.md:70`. **Release blocker.** Exercise actual old binaries, incompatible-reader refusal, backup and restoration. |
| Broad Redis fault injection | High | `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:571–617,729–752`. Existing cases cover some signal interruptions and expiry progress. **Release evidence missing under WF11 and WF13.** Include interruption of result storage, consumption indexes and every purge publication boundary. |
| Atomic store-side signal binding | High | `ManagementSession.Workflows.cs:947–955`, spec 24 §18.10. A competing delivery can close the intended wait before insertion and leave a signal for the next wait. **Release blocker for reliable operator signalling.** Carry expected wait ID, revision, full address and contract into the atomic store decision. |

Confidence is high in the identified implementation and coverage gaps. Release assessments follow the workflow plan’s required conformance cases.

## 6. Final verdict

**Do not freeze `779498f9` as the completed base.**

The most important corrections before handoff are:

1. Prevent expired workflow detail from being used by operator commands.
2. Preserve Redis attributes and complete every purge before removing its marker.
3. Carry the intended signal target and payload contract consistently through HTTP, dashboard and session.
4. Bound deferred-result caching during reordered and parallel replay.
5. Make generation-bound pagination consistent across provider reads and dashboard merging.

Add regression tests for these cases on the applicable providers. The existing oversized-run fixture is an especially good starting point.

The remaining performance and rehearsal work can be tracked separately for qualification, subject to the required evidence gates. The current defects include confirmed metadata loss and admission of commands against expired state. Both conflict with the base handoff criteria in `docs/plans/durable-workflows-plan.md:544–550`.

**Base handoff: NO-GO. Release: NO-GO.**