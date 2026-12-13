# Redis workflow final review

**Verdict — Block the P0–P3 handoff.** The two fix rounds resolve all eight regressions from the previous review, including the fork authorization, pending-effect inheritance and compensation issues. However, the chunked purge introduces a race that can restart an expired run while its records are being deleted. It also deletes attributes that must survive expiry and can leave expired payloads behind indefinitely.

Reviewed `570a00a6 → 779498f9` against the updated workflow specification, retention specification, Redis protocol and acceptance plan.

This was a static review. I made no file changes and did not run the integration suite. `git diff --check` passed. Paths below are relative to `src/Runwick.Redis/` unless otherwise indicated. Confidence is high unless stated otherwise.

## New defects and regressions

### 1. High — An expired run can restart while its history is being purged

`Store/RedisWorkflowStore.Management.cs:680–688,851–861`  
`Store/RedisWorkflowStore.Control.cs:97–106,206–247,307–350`

A completed run has 30 saved steps. A cleanup batch marks it expired, clears its input and deletes nine steps before exhausting its row budget.

An operator submits a rerun targeting one of the remaining steps, using the revision observed before expiry. Expiry advanced the internal CAS counter but left the public revision unchanged. The control decision never checks `DetailExpiredAt`.

The rerun succeeds. Its activation receives empty input, and the next purge batch continues deleting records belonging to the now-active run. Compensation can encounter the same problem.

The activation deserializes that cleared input at `src/Runwick/Workflows/WorkflowActivationHandler.cs:110`.

**Smallest fix:** Reject detail-dependent controls and previews once `DetailExpiredAt` is set. Advance the public revision when marking expiry. Preserve receipt replay for commands that already committed.

Add a test that interrupts cleanup after the first chunk and attempts rerun and compensation before cleanup resumes.

Violates spec 24 §17.6 and WF13. **Release blocker.**

### 2. High — Purge can silently abandon expired payloads

`Store/RedisWorkflowStore.Management.cs:823–830,869–874`

The purge repeatedly runs `HSCAN` from cursor zero. It treats an empty result page as proof that the hash is empty.

After several deletion batches, a sparse result hash can return an empty page with a nonzero cursor. Redis explicitly permits this behavior in its [SCAN guarantees](https://redis.io/docs/latest/commands/scan/).

The code moves to the next hash and eventually removes the run from `wf:ix:purge`. Remaining results or messages are then unreachable by future cleanup passes.

**Smallest fix:** Follow nonzero cursors across empty pages. Confirm that each hash is empty before clearing the purge marker. Restarting at zero after a successful deletion is reasonable.

The oversized-run test at `tests/Runwick.Harness/Workflows/WorkflowManagementTests.cs:725–729` checks remaining step and attempt records but cannot detect orphaned result fields after their corresponding step records disappear. Assert the underlying Redis hash cardinalities too.

Violates spec 24 §17.6 and WF13. **Release blocker.**

### 3. High — Detail expiry deletes retained attributes

`Store/RedisWorkflowStore.Management.cs:748,814–855`  
`Store/RedisWorkflowStore.cs:580–597`

The new `DetailParts` string contains `a`, the run's attribute hash.

A completed run has the attribute `customer=42`. Cleanup expires its detail and deletes the attribute hash. The shared `wf:attrs` index still contains the original member.

Subsequent attribute lookup finds that member, rechecks the now-empty hash and excludes the run. The retained attribute is lost and the index contains a stale entry.

**Smallest fix:** Remove `a` from `DetailParts`. Test that both direct attribute reads and indexed lookup survive completed and failed detail expiry.

Spec 24 §17.6 explicitly retains attributes. WF44 also requires pruning coverage.

### 4. High — Drain handling still refuses child finishes and operator cancellations

`Store/RedisWorkflowStore.cs:248–252,1083–1085,1115–1121`  
`Store/RedisWorkflowStore.Control.cs:34–61,138–146`  
`Lua/prelude.lua:573–575`

A child workflow finishes while its parent is parked and the application is draining.

The child's finish stages the parent's activation. That makes the entire transaction creation-gated, so Redis refuses it. The deferred-wake retry explicitly excludes transitions carrying a staged Finish.

The child outcome and parent wake therefore remain uncommitted. The activation has to retry. An operator cancellation of a waiting run encounters a related failure because `ControlAsync` has its own commit loop without deferred-wake handling.

Direct signals and client cancellation now follow the intended path.

**Smallest fix:** Allow wake-only transitions to retry without staging their activation, including staged finishes and operator cancellation. Keep the Finish receipt and control receipt in their respective atomic commits. Continue refusing genuinely new children and successors during drain.

Violates spec 24 §11. **Release blocker.**

### 5. High — Step and history pages can cross generations or expiry

`Store/RedisWorkflowStore.Management.cs:462–466,474–489,493–504`  
`src/Runwick/Management/ManagementSession.Workflows.cs:439–463`

The steps reader fetches the run head at generation 1. An operator reruns the workflow, advancing it to generation 2. The reader then fetches the new step and wait hashes.

The session checks the cursor against the previously fetched generation-1 head and accepts it. The caller receives generation-2 records through a generation-1 cursor.

Expiry between the two reads can similarly return partially deleted history through a head that still says detail is retained.

**Smallest fix:** Fetch the head and requested record hashes in the same `wf_read` invocation. Use that single snapshot for expiry and cursor checks.

Violates spec 24 §17.2 and WF31.

### 6. Medium — A resumed purge can exceed the shared byte budget

`Store/RedisStore.Retention.cs:35–45`  
`Lua/ops/cleanup.lua:115,252–257`

The first batch marks a run and records its expiry count. The next batch deletes the remaining 40 KiB of workflow detail under a 64 KiB budget, without marking another run.

`WF_PENDING` is now zero because the earlier batch consumed the expiry count. Lua grants the first ordinary job its oversized-item exception and deletes another 40 KiB.

The batch has deleted 80 KiB under a 64 KiB limit.

**Smallest fix:** Pass `w.Rows > 0` separately into the cleanup script. Base the first-item exception on work performed in this batch. Keep the pending expiry counter solely for progress accounting.

Violates spec 17 §4.1 and spec 24 §17.6.

### 7. Medium — Changing both horizons to forever strands existing purges

`Store/RedisWorkflowStore.Management.cs:607–617`

An oversized run is marked expired. Before the next batch, an administrator changes both detail horizons to keep forever.

Both cleanup classes return before `PurgeMarkedAsync`. The already-expired run remains inaccessible, but its remaining records are never reclaimed.

**Smallest fix:** Finish previously marked purges before checking whether the policy permits marking additional runs.

Violates spec 24 §17.6.

### 8. Medium — Interrupted expiry can be charged to the wrong UTC day

`Store/RedisWorkflowStore.Management.cs:685–688`  
`Lua/ops/cleanup.lua:244–257,270–273`

A workflow expires immediately before midnight. The process stops before the cleanup script runs.

After midnight, the next cleanup script publishes yesterday's summary before consuming the pending workflow count. That expiry appears in today's totals instead.

The cumulative count survives the interruption. The daily audit remains inaccurate.

**Smallest fix:** Associate pending expiry counts with their UTC day and consume the previous day's count before closing its summary.

Violates spec 17 §4.2.

### 9. Medium — Attribute pagination breaks valid multiline values

`Store/RedisWorkflowStore.Control.cs:538–557`  
`Lua/ops/wf_read.lua:32–38`  
`src/Runwick/Workflows/WorkflowDefinition.cs:281–289`

An attribute value contains `a\nb`, which passes the length-based validation.

The new lookup joins its lexical bounds with a newline. Lua splits the combined argument at the first newline, including one inside the attribute itself. Redis receives malformed range bounds.

**Smallest fix:** Pass the two bounds separately or use length-prefixed framing. Add multiline attribute names and values to the lookup tests.

Violates spec 24 §14.4 and WF44.

### 10. Medium — A timer that fires while paused loses its wait metric

`Store/RedisWorkflowStore.cs:751–753,776–786,807–812`  
`src/Runwick/Workflows/WorkflowTelemetry.cs:49–55`

A paused workflow's timer fires. Claim resolves the wait, changes the run to ready and returns without recording the timer ID in `Woke`.

Resume stages an ordinary activation with no wait ID. The next fresh claim consequently reports no resolved wait, and `wait.duration` is never recorded.

**Smallest fix:** Persist the timer ID through `Woke(run, waitId)` before taking the paused-claim return path.

Violates spec 24 §19.1.

## Standards

### Previous findings 1–5

| Item | Severity | Verdict | Verification |
|---|---|---|---|
| 1. Creation during drain | High | **Partial** | `RedisWorkflowStore.cs:222,248,544`. Creation is gated and direct signals retain their wake. Child finishes and operator cancellation still fail as described in finding 4. |
| 2. History continuity | High | **Fixed** | `RedisWorkflowStore.cs:346`, `RedisStore.cs:177–181,283–294`. A read at revision 150 followed by a restored primary at 120 triggers the continuity check. |
| 3. Staged Finish deadline | Medium | **Fixed** | `wf_commit.lua:73–77`. An expired Finish is refused before publication. |
| 4. Unbounded history reads | High | **Partial** | `RedisWorkflowStore.cs:378–389,421–428,717,830,1128`. Saved results and consumed messages are excluded from claims. Full attempt histories and several other unrestricted reads remain. |
| 5a. Detail-byte budget | Medium | **Partial** | `RedisWorkflowStore.Management.cs:674–701,834–861`. Record bytes are counted. The resumed-purge exception remains, as described in finding 6. |
| 5b. Interrupted cleanup progress | Medium | **Partial** | `wf_commit.lua:104`, `cleanup.lua:252–273`. Pending counts survive interruption and are consumed atomically. UTC-day attribution remains incorrect, as described in finding 8. |

### Remaining bounded-read concern

`Store/RedisWorkflowStore.Management.cs:481,500,519,775–782,824–837`  
`Store/RedisWorkflowStore.Control.cs:97`  
`Store/RedisWorkflowStore.cs:421–428,1128`  
`src/Runwick/Management/ManagementSession.Workflows.cs:890`

**High.** A run with thousands of attempts still transfers every attempt record on each claim just to reconstruct maximum attempt numbers. Continuation reads the entire consumed-message hash. Operator controls and management signal validation still retrieve complete histories.

The new purge also reads result values before enforcing its byte budget. With `ScanPage = 200`, a page of 256 KiB results can transfer approximately 50 MiB before the client selects the records it may delete.

The paged management readers exclude saved result hashes, which is an improvement, but still fetch entire metadata or history hashes.

**Smallest fix:** Maintain attempt maxima alongside attempt writes, separate the message-ID index from consumed payloads, select only the records required by each control, and enforce purge read budgets inside Redis. Add ordered record indexes or explicit bounded-read refusals for oversized management histories.

Confidence is high in the allocation paths and medium in their operational severity without measurements.

### Maintainability

**Low — Judgment call.** `RedisWorkflowStore.Management.cs:519,748` uses separate strings of single-character hash suffixes to define complete reads and purge behavior. The accidental deletion of retained attributes demonstrates the maintenance risk. Named hash constants and an explicit list of expirable record types would make the retention contract easier to review.

## Spec

### Previous regressions N1–N8

| Item | Severity | Verdict | Verification |
|---|---|---|---|
| N1. Fork destination queue | High | **Fixed** | `RedisWorkflowStore.Control.cs:267–274`. A fork authorized for queue B retains B when its source is on A. |
| N2. Pending effect inherited by fork | High | **Fixed** | `RedisWorkflowStore.Control.cs:455–458,479`. Preview and execution reject a pending step before the cut. |
| N3. Compensation stranded by cancellation | High | **Fixed** | `RedisWorkflowStore.cs:765–772,1296–1299`, `RedisWorkflowStore.Control.cs:498–512`. Active compensation waits survive abandonment and remaining waits retire when cleanup becomes eligible. |
| N4. False timeout on completed run | Medium | **Fixed** | `RedisWorkflowStore.cs:52,676`. Compensation of a terminal run cannot latch an elapsed deadline. |
| N5. Fork start fingerprint | Medium | **Fixed** | `RedisWorkflowStore.Control.cs:267–273`. An identical subsequent start uses the same canonical input, version, destination queue and timeout fingerprint. |
| N6. Runtime profile failure | High | **Fixed** | `RxRunner.cs:165–169`. Every creation-gated operation is refused during profile failure, including Background and Settlement operations. |
| N7. Maintenance reads | Medium | **Fixed** | `wf_read.lua:14–16`. An existing connection receives `application_maintenance`. |
| N8. Audit filtering cost | Medium | **Fixed** | `mread.lua:18–23`, `RedisWorkflowStore.cs:570`. Queue filtering uses the immutable queue field and immediately excludes an empty queue set. |

### Previous findings 6–17

| Item | Severity | Verdict | Verification |
|---|---|---|---|
| 6. Stale activation ownership | High | **Fixed** | `RedisWorkflowStore.cs:730–739,661–669`, `wf_commit.lua:36–41`. Expired attempts cannot reclaim or checkpoint. |
| 7. Reused child ID | High | **Fixed** | `wf_commit.lua:80–97`. Dispatch reuse substitutes the actual child ID and refuses an existing link. |
| 8. Stale child outcome | High | **Fixed** | `RedisWorkflowStore.cs:1364–1375`, `retry.lua:25–40`. A concurrent retry changes the guarded revision and forces another decision. |
| 9. Child history retention | High | **Fixed** | `cleanup.lua:149–156`. An outstanding child link protects its terminal job. |
| 10. Compensation recovery | High | **Fixed** | `RedisWorkflowStore.cs:1397–1428`. A missing compensation activation is eligible for repair. |
| 11. Fork effect ownership | High | **Fixed** | `RedisWorkflowStore.Control.cs:279–281,328–331,455–458`. Inherited effects retain provenance and cannot be compensated by the fork. |
| 12. Parent expiry guard | High | **Fixed** | `RedisWorkflowStore.Management.cs:658–666`. A concurrent parent or successor change invalidates the expiry decision. The separate post-mark race is finding 1. |
| 13. Expiry scan starvation | Medium | **Fixed** | `RedisWorkflowStore.Management.cs:624–635,709–739`. Protected runs advance a persistent cursor. |
| 14. Exact cell counts | Medium | **Fixed** | `RedisWorkflowStore.Management.cs:327–380,391–417`. Each count or bucket query reads its registry and cardinalities at one revision and retries newly discovered cells. |
| 15. Re-parked timer index | Medium | **Fixed** | `RedisWorkflowStore.cs:1045–1056`. Existing waits retain timer jobs and contribute to the earliest due time. |
| 16. Multiline cell keys | Medium | **Fixed** | `RedisWorkflowStore.Management.cs:74–80,120–130`. Tuple-based membership preserves the complete error-code key. |
| 17. Attribute lookup truncation | Medium | **Partial** | `RedisWorkflowStore.Control.cs:542–568`. Pagination, complete attribute revalidation and explicit budget refusal are implemented. Multiline values introduce finding 9. |

## On-demand value reads and replay

### Ownership fencing — Correct for the documented read contract

`Store/RedisWorkflowStore.cs:834–885`

Step and wait values are returned by the same Redis script that reads the owner's attempt ID. Consumed-message resolution spans three reads, with ownership checked in the first and last. The final message must also identify the requested consuming wait.

If another attempt claims the run between those reads, the old reader fails with `workflow_ownership_lost`.

**Residual limitation, Medium:** These reads check stored ownership without checking the activation job's current lease. An attempt whose lease expired before another claim can still read values. Writes remain independently lease-fenced.

Spec 24 §2.3 explicitly requires the live lease check for claims and fenced writes. I would retain this as a documented limitation under the current read contract. If reads must stop immediately at lease expiry, check the owning job's state, attempt and lease inside `wf_read`.

### Missing values and crash recovery — Correct in the normal replay path

`Store/RedisWorkflowStore.cs:601–647,834–885,1634–1637,1689–1696`  
`src/Runwick/Workflows/WorkflowContext.cs:601–641,1097–1112,1295–1304`

The result and metadata marker share a commit. Consumed messages move into `:c` with their consumption record. Patch decisions stay inline.

When replay requests a deferred result that is absent, the engine records a fatal store fault. A missing consumed group member follows the same path. I found no ordinary path that silently substitutes a default for a missing deferred value.

The previous `StoreOutcomeUnknownException` handling also survives the merge at `RedisWorkflowStore.cs:225–230` and `WorkflowActivationHandler.cs:224–249`.

The expiry race in finding 1 remains an independent way to invalidate the assumptions these reads rely on.

### Engine item 10b — Accept the rejection

`docs/spec/24-workflows.md:85–88`  
`src/Runwick/Workflows/WorkflowContext.cs:164–190,466–507`

**Low under the revised contract.**

Reversing two already-saved serial operations is accepted when their identities and digests still match. Neither body executes again.

The reasoning is sound for the current model. Parallel branches can deliver saved results in a different order during replay, and the recorded delivery order cannot reliably establish a required serial dependency.

The trade-off is that reordered code can reuse results in a different semantic context. That deserves clear documentation and versioning guidance. I would not restore a global order check or block release on this case alone.

## Tests and deliberate deferrals

| Item | Severity | Status and release assessment |
|---|---|---|
| Replay-data lease test | High | **Fixed.** `tests/Runwick.Harness/Workflows/WorkflowStoreDataTests.cs:34–37` now reserves and begins a real activation before claiming it. |
| Exact wait metrics | Medium | **Partial.** Signal and child wake IDs persist across ordinary pauses. A paused timer still loses its metric. See finding 10. |
| Dependencies after a crash | Medium | **Documented gap.** `WorkflowContext.cs:125–155`, spec 24 §19.8. Replay can add a delivered sibling to a new operation's dependencies. Preserve continuation-specific dependencies if exact reconstruction becomes required. No independent release blocker. |
| Frontier CPU | Medium | **Deferred.** `WorkflowContext.cs:143–148`. Repeated list scans can become quadratic during wide fan-out. Use indexed membership and ordered removal if WF22 demonstrates a regression. No independent blocker without a measured budget failure. |
| SQLite revision-4 job fixture | Low | **Missing.** `tests/Runwick.Sqlite.Tests/SqliteWorkflowTests.cs:332–357` seeds application, receipt and audit rows. Add a genuine ordinary job and verify it after migration. This contributes to the WF21 evidence gap. |
| Released-binary rehearsal | Medium | **Partial.** `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:819–851` now covers a pending intent, but still simulates layout 3 by changing metadata. Rehearse a genuine v0.3.0 upgrade and restore before release. |
| Broad Redis interruption coverage | Medium | **Partial.** `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:583–623,746–752`. Twelve signal interruptions and the cleanup boundary are covered. Exercise publication boundaries for park, continuation, Finish and controls, asserting exact recovered outcomes. Required WF11 evidence remains incomplete. |
| Atomic management signal binding | High | **Partial and explicitly deferred.** `ManagementSession.Workflows.cs:890–897,947–954`, `RedisWorkflowStore.cs:1176–1219`. Another signal can resolve the displayed wait between validation and commit, leaving the operator's message buffered for a later wait. Carry the expected wait ID and address into the guarded transition. I would block release of the targeted operator-signal guarantee until this is fixed. |

The migration and fault-injection deferrals are gaps in release evidence. The delivery plan explicitly requires WF11 and WF21 in the provider conformance matrix at B8 and again at P3.

## Final verdict

**Do not advance this Redis base to P0–P3 yet.**

The minimum corrections before handoff are:

1. Prevent expired runs from being reactivated during purge.
2. Finish hash scans correctly and preserve retained attributes.
3. Preserve child finishes and operator cancellations during drain.
4. Read management page heads and records consistently.
5. Correct the shared cleanup budget and add interruption tests that inspect the remaining physical Redis records.

The fork, lease and compensation fixes are credible. The owner-checked deferred-value path is also a substantial improvement. The remaining retention and drain defects directly affect durable workflow correctness and exceed what I would accept as documented post-base gaps.