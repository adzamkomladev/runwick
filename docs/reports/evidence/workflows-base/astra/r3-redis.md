# Redis workflow review — Round 3

**Verdict — No. Hold the P0–P3 handoff.**

Round 3 fixes the principal retention races, preserves attributes, repairs drain-time commits and makes management pages consistent. Two correctness issues still warrant a hold.

1. A signal explicitly bound to one wait can be delivered to a later wait.
2. Recovery can indefinitely overlook a lost timer or a deferred activation under sustained traffic.

Both can change a workflow's durable outcome or leave it stuck. The remaining findings can go to Sol as known gaps.

Reviewed `779498f9 → 7b85e410`, including the three Astra changes in `docs/spec/24-workflows.md`, the Redis implementation and relevant shared tests. This was a static review. I made no file changes and did not run the integration suite. The Redis-scoped `git diff --check` passed.

Paths below are relative to `src/Runwick.Redis/` unless otherwise indicated. Confidence is high unless stated otherwise.

## Spec

### Handoff blockers

#### B1. High — A targeted signal can escape into a later wait

**Partially fixed.**

`Store/RedisWorkflowStore.cs:783–799,1205–1260,1737–1752`  
`src/Runwick/Workflows/WorkflowContext.cs:1092–1094,1129–1137`  
`src/Runwick/Workflows/IWorkflowStore.cs:276–280`

The new revision and wait-address checks correctly handle competing deliveries while the run is waiting. The remaining problem is delivery while the run is ready or running.

A concrete sequence:

1. A workflow parks with a delayed step retry and an open FIFO event read.
2. An operator pauses it. The retry timer fires, leaving the run ready, paused and without an activation. The event read remains open.
3. Two operators submit different message IDs targeting that read, both using its current revision.
4. Both messages pass validation. The first is buffered because the run is ready. That write changes the internal CAS counter, but leaves the public revision and wait state unchanged.
5. The second message also passes, even after a CAS retry.
6. Resume allows replay to consume the first message. A subsequent read at the same address can consume the second.

`WfMessage` has no field preserving the requested wait ID. The engine selects buffered messages by address and acceptance order.

This violates the targeted-delivery guarantee in spec 24 §17.4.

**Smallest fix:** Atomically reserve the named wait when accepting a targeted message, and make replay honor that reservation. Reject another message targeting the reserved wait. A simpler interim policy is to refuse targeted delivery when immediate resolution is impossible, with the corresponding contract change. Preserve ordinary unbound buffering.

Add a regression test with a paused ready run, two distinct targeted messages and a later read at the same address.

**Confidence: High. Release blocker.**

#### B2. High — Recovery sweeps can fail to return to older runs

**Missing in Redis.**

`Store/RedisWorkflowStore.cs:1370,1420–1424,1470–1475`  
`src/Runwick/Worker/BackgroundLoops.cs:242–270`  
`tests/Runwick.Harness/Workflows/WorkflowLifecycleTests.cs:670–726`

The revised specification requires a fixed upper bound for each recovery sweep. Redis retains the cursor but computes a new timer cutoff on every pass. Its active-run scan has no upper bound either.

Consider a recovery page of one:

1. Recovery visits an overdue wait whose timer is healthy.
2. That timer job is subsequently cancelled or lost.
3. Another wait becomes due before each subsequent recovery pass.
4. Every page is full, so `_timers` advances continuously.
5. Recovery never returns to the first wait.

The same issue affects `_sweep` when newer active run IDs continuously fill each page. A parent made ready without an activation during drain can remain behind that cursor after admission reopens.

Production uses pages of 100 approximately once a second. Sustained arrivals above that rate make this a practical concern.

The new shared wraparound test exercises the SQL stores. Its fixture manipulates SQL wait timestamps, and the Redis tests have no equivalent.

**Smallest fix:** Capture the highest active run ID and the timer cutoff at the beginning of their respective sweeps. Retain those bounds across pages and reset them when each sweep ends. Add Redis versions of the wraparound tests using pages of one.

Violates spec 24 §11, particularly lines 230–231.

**Confidence: High. Release blocker.** The underlying cursor behavior predates round 3. Round 3 introduced an explicit guarantee that Redis still fails to implement.

### Known gaps for Sol

#### G1. Medium — Interrupted expiries can still be counted on the wrong UTC day

`Store/RedisWorkflowStore.Management.cs:702–705`  
`Lua/ops/cleanup.lua:249–266`

Monday's last successful batch records Monday as `p.day`. Tuesday's first workflow expiry commits, but cleanup stops before the Lua batch. Cleanup resumes Wednesday.

The script aggregates every pending count older than Wednesday into `earlier` and adds it to Monday's summary. If no previous progress exists, it credits Wednesday instead.

The new test at `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:859–889` covers yesterday's pending count with yesterday's progress already present. That case works.

**Smallest fix:** Group pending counts by their actual UTC day. Close each outstanding day independently, including days with no previously stored progress.

Spec 17 §4.2 and spec 24 §17.6. **Confidence: High.**

#### G2. Medium — Expired previews lose their expiry blocker

`Store/RedisWorkflowStore.Control.cs:416–430,491–504`  
`src/Runwick/Management/ManagementSession.Workflows.cs:726–729`

After cleanup deletes the requested step, rerun and fork previews return `step_not_found`. The plan looks for the step before checking `DetailExpiredAt`.

Compensation preview instead takes the management detail-expired exception path.

The actual control decisions prevent reactivation, so the original destructive race is closed.

**Smallest fix:** Return an empty preview with the `detail_expired` blocker before inspecting steps or waits. Apply the same convention to compensation preview.

Spec 24 §17.6. **Confidence: High.**

#### G3. Medium — A permitted edit can recreate history after purge

`Store/RedisWorkflowStore.Control.cs:116–120,305–318,374–383`  
`Store/RedisWorkflowStore.Management.cs:91–94,894–905`

An expired source remains eligible for edit-and-rerun, which creates an independent run from replacement input. That command also writes a history entry to the expired source's `:h` hash.

If the purge marker has already been removed, the new history record has no future cleanup path. The source no longer belongs to the completion index.

The same race exists between the final `EXISTS` read and marker removal.

**Smallest fix:** Keep the permitted edit and its management audit, but avoid creating inaccessible detail history for an expired source, or re-enqueue that history for cleanup atomically with the write.

Spec 24 §17.6. **Confidence: High.**

#### G4. Medium — Redis still sizes another run's history before marking it

`Store/RedisWorkflowStore.Management.cs:688–695,789–815`  
`tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:787–798`

The revised retention contract says to mark a run when its input and result fit, then charge individual records as they are deleted.

After the first run, Redis still invokes `FitsAsync` to examine the remaining candidate's record hashes. A small input with large history therefore waits for another batch even when its mark fits.

The existing test explicitly expects this older behavior.

**Smallest fix:** Remove the `FitsAsync` preflight. Charge input and result at marking, then use the existing chunk budget for records. Update the test to distinguish runs marked from records physically deleted.

Spec 24 §17.6. **Confidence: High.**

#### G5. High — Management and activation reads remain incompletely bounded

`Store/RedisWorkflowStore.Management.cs:469,485–491,504–506,531–564,847–860`  
`Store/RedisWorkflowStore.Control.cs:105,239,400`  
`Store/RedisWorkflowStore.cs:428–435,1157,1582`

The new metadata reader avoids the ordinary result and inbox hashes. However:

- The run document still contains the workflow result.
- Superseded records contain serialized copies of steps and waits, including their results.
- Claims still retrieve every attempt to reconstruct maximum attempt numbers.
- Continuation retrieves consumed payloads to recover message IDs.
- Controls still request `Parts.All`.
- A purge scan can transfer a large page of results before the client applies its byte budget.

For example, 200 results of 256 KiB each can produce approximately 50 MiB of values for a cleanup operation with a much smaller deletion budget.

**Smallest fix:** Separate result-bearing records from metadata, maintain attempt maxima and message-ID indexes, request only the records required by each control, and enforce purge read limits inside Redis.

Spec 24 §§2.2, 17.2 and 17.6.

**Confidence: High in the allocation paths, medium in operational severity.** Carry this into WF22 and the soak. A measured workload failure would change its handoff assessment.

#### G6. Medium — Management can reject a duplicate before Redis sees it

`src/Runwick/Management/ManagementSession.Workflows.cs:906–925,958–967`  
`Store/RedisWorkflowStore.cs:1215–1224`

An operator submits a valid message to a string-valued wait and loses the reply. The workflow advances to an integer-valued wait at the same address. An unbound resend of the original request fails management's current payload-type check before reaching Redis's duplicate check.

The store itself correctly prioritizes stored message IDs.

**Smallest fix:** Include duplicate detection in the guarded contract-validation decision, preserving authorization and basic request validation. Add a lost-response test where the next wait has a different payload type.

Spec 24 §17.4. **Confidence: High.**

## Round 3 disposition of the ten final findings

| # | Severity | Status | Verification |
|---|---|---|---|
| 1. Reactivation during purge | High | **Partial** | `Control.cs:111–120`, `Lua/prelude.lua:913–928`. Rerun, fork and compensation are refused after marking. Receipt replay survives. Preview handling remains G2. |
| 2. Abandoned sparse hashes | High | **Fixed** | `Management.cs:835–905`. Empty pages follow nonzero cursors. Every detail hash is checked before marker removal. The separate history recreation issue is G3. |
| 3. Retained attributes deleted | High | **Fixed** | `Management.cs:765–769`. `DetailParts` excludes `a`. Shared tests check physical deletion and subsequent indexed lookup. |
| 4. Child Finish and operator cancellation during drain | High | **Fixed** | `RedisWorkflowStore.cs:219–256,547–558,1093–1152`, `Control.cs:32–53`. Deferred retries preserve Finish and control receipts. Recovery progress remains B2. |
| 5. Pages cross generations or expiry | High | **Fixed** | `Management.cs:465–507`. Head and records now come from one script. An intervening rerun cannot mix their revisions. |
| 6. Resumed purge exceeds shared byte budget | Medium | **Fixed** | `RedisStore.Retention.cs:32–45`, `cleanup.lua:104–116,267`. The first-item exception now depends on work in this batch. |
| 7. Forever horizons strand purges | Medium | **Fixed** | `Management.cs:623–634`. Existing purges run before checking the current horizon. |
| 8. Wrong UTC day | Medium | **Partial** | `cleanup.lua:249–266`. Ordinary midnight rollover works. Missing progress and skipped days remain G1. |
| 9. Multiline attribute bounds | Medium | **Fixed** | `RedisWorkflowStore.cs:35–36`, `Control.cs:568`, `wf_read.lua:36–45`. UTF-8 byte-length framing preserves both bounds. All lexical callers use the helper. |
| 10. Paused timer metric | Medium | **Fixed** | `RedisWorkflowStore.cs:783–799,823–825`. The paused claim saves the wait ID, and the next fresh claim reports it once. |

The shorthand `Control.cs` and `Management.cs` refers to the corresponding `RedisWorkflowStore` partial files.

The shared physical-retention assertion at `tests/Runwick.Harness/Workflows/WorkflowManagementTests.cs:871–884` is particularly useful. It checks all ten expirable hashes and the purge marker, including orphaned records that ordinary workflow reads could miss.

## Earlier findings retained in the final report

### Previous findings 1–17

| Item | Severity | Status | Verification |
|---|---|---|---|
| 1. Creation during drain | High | **Fixed** | `RedisWorkflowStore.cs:223–256,551,572`. New work stays gated while deferred wakes commit. |
| 2. History continuity | High | **Fixed** | `RedisWorkflowStore.cs:353`, `RedisStore.cs:177–181,283–294`. A restored primary behind an observed revision fails continuity. |
| 3. Staged Finish deadline | Medium | **Fixed** | `wf_commit.lua:73–77`. An expired Finish cannot publish. |
| 4. Unbounded history reads | High | **Partial** | `RedisWorkflowStore.cs:428–435,1157`. See G5. |
| 5a. Detail-byte budget | Medium | **Fixed** | `RedisStore.Retention.cs:37–45`, `cleanup.lua:116`. Shared deletion accounting is corrected. |
| 5b. Interrupted cleanup progress | Medium | **Partial** | `cleanup.lua:249–284`. Cumulative progress survives, daily attribution remains G1. |
| 6. Stale activation ownership | High | **Fixed** | `RedisWorkflowStore.cs:668–680,737–746`, `wf_commit.lua:36–43`. Expired attempts cannot claim or checkpoint. |
| 7. Reused child ID | High | **Fixed** | `wf_commit.lua:82–95`. Dispatch reuse substitutes the actual child and refuses an existing link. |
| 8. Stale child outcome | High | **Fixed** | `RedisWorkflowStore.cs:1402–1413`. A concurrent retry invalidates the guarded outcome. |
| 9. Child history retention | High | **Fixed** | `cleanup.lua:137–151`. An undelivered child link protects its terminal job. |
| 10. Compensation recovery | High | **Fixed** | `RedisWorkflowStore.cs:1434–1466`. Missing compensation activations qualify for repair, subject to B2. |
| 11. Fork effect ownership | High | **Fixed** | `Control.cs:293–296,342–345`. Inherited effects retain provenance and cannot be undone by the fork. |
| 12. Parent expiry guard | High | **Fixed** | `Management.cs:680–686`. A concurrent parent or successor change invalidates marking. |
| 13. Expiry scan starvation | Medium | **Fixed** | `Management.cs:641–651,727–757`. Protected candidates advance the stored cursor. |
| 14. Exact cell counts | Medium | **Fixed** | `Management.cs:326–378,392–417`. Registry and counts share a revision, with retries for newly discovered cells. |
| 15. Re-parked timer index | Medium | **Fixed** | `RedisWorkflowStore.cs:1074–1085`. Existing waits receive timer jobs and contribute to earliest due time. |
| 16. Multiline cell keys | Medium | **Fixed** | `Management.cs:74–80,120–130`. Tuple membership preserves complete keys. |
| 17. Attribute lookup truncation | Medium | **Fixed** | `Control.cs:552–590`. Pagination, full revalidation and explicit budget refusal survive the framing change. |

### Previous regressions N1–N8

| Item | Severity | Status | Verification |
|---|---|---|---|
| N1. Fork destination queue | High | **Fixed** | `Control.cs:280–288`. The authorized destination queue survives copying source input. |
| N2. Pending effect inherited by fork | High | **Fixed** | `Control.cs:474–477`. A pending step before the cut blocks the fork. |
| N3. Compensation stranded by cancellation | High | **Fixed** | `RedisWorkflowStore.cs:771–779,1334–1337`, `Control.cs:515–534`. Active compensation waits survive abandonment until cleanup. |
| N4. False timeout on completed run | Medium | **Fixed** | `RedisWorkflowStore.cs:54–55,683`. Compensation of a terminal run cannot latch an elapsed deadline. |
| N5. Fork start fingerprint | Medium | **Fixed** | `Control.cs:280–281`. The copied input and destination contract determine the fingerprint. |
| N6. Runtime profile failure | High | **Fixed** | `RxRunner.cs:165–169`. Every creation-gated operation is refused during profile failure. |
| N7. Maintenance reads | Medium | **Fixed** | `wf_read.lua:18–20`. An existing connection receives the maintenance refusal. |
| N8. Audit filtering cost | Medium | **Fixed** | `mread.lua:17–24`. Queue checks use the immutable queue field and exclude an empty grant set immediately. |

## Replay, engine integration and evidence

| Item | Severity | Status | Assessment |
|---|---|---|---|
| Replay-value ownership | Medium | **Fixed** | `RedisWorkflowStore.cs:296–305,863–889`, `wf_read.lua:49–52`. Reads now verify the owning job, attempt and live lease, including the final consumed-message read. |
| Missing replay values and crash recovery | High | **Fixed** | `RedisWorkflowStore.cs:608–655,883–901`, `WorkflowContext.cs:714–724,765–775`. Missing required values fault the activation. Unknown Finish outcomes retain receipt recovery. |
| RetirePendingAsync | High | **Fixed** | `RedisWorkflowStore.cs:954–965`, `WorkflowContext.cs:859–866,905–920`. Abandonment during the initial pending save deletes that pending row under the ownership fence. Previously pending effects survive. |
| Cut dependency list | Medium | **Fixed** | `WorkflowContext.cs:147–149,586–606`, `RedisWorkflowStore.cs:1664–1675,1720–1734`. Redis preserves all 17 entries. A complete list of 16 is distinguishable. |
| Replay-data lease test | High | **Fixed** | `WorkflowStoreDataTests.cs:34–37`, `WorkflowSafetyTests.cs:44–51`. Real leases and expired-owner reads are covered. |
| Exact wait metrics | Medium | **Fixed** | `WorkflowTelemetryTests.cs:276–321`. The paused-timer regression now has shared coverage. |
| Atomic management signal binding | High | **Partial** | Waiting-state validation works. B1 remains. |
| Reordered saved operations, engine 10b | Low | **Fixed under revised contract** | Spec 24 §2.4, line 91. Reordering previously saved operations is explicitly permitted when their identities and digests match. |
| Dependencies after a crash | Medium | **Partial, documented** | Spec 24 §19.8, line 528. New operations can acquire additional replay dependencies. Retain the documented limitation. |
| Frontier CPU | Medium | **Missing optimization** | `WorkflowContext.cs:165–172`. Repeated list removal can become quadratic. Measure wide fan-out under WF22 before changing representation. |
| SQLite revision-4 job fixture | Low | **Missing** | `tests/Runwick.Sqlite.Tests/SqliteWorkflowTests.cs:405–430`. Still seeds application, receipt and audit rows. Add a real ordinary job to the upgrade fixture. |
| Released-binary rehearsal | Medium | **Partial** | `RedisWorkflowTests.cs:945–991`. The pending-intent check remains useful. A real v0.3.0 upgrade and restore still needs rehearsal. |
| Broad Redis interruption coverage | Medium | **Partial** | `RedisWorkflowTests.cs:571–622,792–797`. Extend interruption testing across park, continuation, Finish and controls, checking exact recovered outcomes. |

**Drain-loop observation — Medium, medium confidence.** `src/Runwick/Workflows/WorkflowContext.cs:262–274` and `HandlerPump.cs:21–35,111–125` count started callbacks and wait for tracked work. A callback already executing when the drain samples `Executed` can enqueue another callback behind the barrier. If the drain continuation wins the scheduling race, it can observe exactly one additional started item and no tracked work while another callback remains queued. Add a nested-post barrier test and make the quiet decision on the pump, with an empty-queue check. I would track this with the engine review and soak.

The Redis counterpart of the repeatable-read page requirement is satisfied by the single `wf_read` invocation. PostgreSQL transaction isolation belongs to the SQL review.

## Standards

Two maintainability issues remain. Both are judgment calls.

- **Low — Missing.** `RedisWorkflowStore.Management.cs:531–532,769`. Complete reads, metadata projections and expiry still use separate strings of single-character hash suffixes. A future record type can easily be included in the wrong set. Introduce named record types and explicit retention membership.
- **Low — New duplication.** `RedisWorkflowStore.cs:1230–1233,1252–1254`. Target validation and delivery independently select eligible waits. Select the eligible wait once and use that decision throughout the transition.

No additional hard coding-standard violation was found in the Redis diff.

## Final recommendation

**Hold the base for B1 and B2 only.**

Before handoff, demonstrate that two targeted messages cannot escape a single reserved wait, and that Redis recovery revisits an older lost timer and deferred activation while newer pages remain continuously full.

Carry G1–G6, the engine drain scheduling test, bounded-read measurements, remaining WF11 interruption coverage and WF21 rehearsal into Sol's adversarial pass and the 24-hour soak. The original destructive purge race and drain-time commit refusals are sufficiently addressed to remove them from the blocker list.