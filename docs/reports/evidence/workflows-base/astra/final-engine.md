# Final engine review — `570a00a6` → `779498f9`

**Verdict: hold the base before P0–P3.** The fixes address most earlier findings, but I reproduced remaining defects involving replay admission, cancellation, compensation and on-demand history reads.

| Re-check findings | Count |
|---|---:|
| Fixed | 14 |
| Partial | 7 |
| Missing | 0 |

I reviewed the specified engine, contracts and testing code, including the provider implementations where they determine engine behavior. `Runwick.Contracts` has no changes in this range.

I also compiled the actual engine and testing sources in memory using .NET 10. All 33 suspension test cases and 28 harness test cases passed when invoked individually. Additional probes exposed the failures below.

File references are relative to `src/Runwick/Workflows/` unless otherwise indicated. Confidence is **high** throughout unless specified.

## Standards

### 1. High — On-demand reads can still consume gigabytes

**Re-engine 7 — Partial. Release blocker.**

`WorkflowContext.cs:605–652`  
`tests/Runwick.Harness/Workflows/BoundedReads.cs:15–28,54–61`

The metadata-only claim is implemented correctly. The read-ahead cache itself has no size limit, and concurrent requests do not reserve the values they are already fetching.

I reproduced both problems.

| Probe | Observed |
|---|---:|
| 64 saved steps replayed in parallel | 64 store requests |
| Individual values requested | 904 |
| Values still cached after all 64 completed | 63 |
| 10,000 saved steps replayed in order 1, 17, 33, … | 9,375 cached after 625 calls |

The last case completed successfully. At the permitted 256 KiB per result, those cached values alone could occupy **2.29 GiB**. The probe used small values and measured the actual cache count.

Parallel replay also allows later responses to put already-consumed values back into the cache. The existing bounded-read test exercises serial, ordered replay.

**Smallest fix:** Cap speculative caching by bytes or pages, share outstanding requests for the same values, discard responses for already visited steps, and limit concurrent reads. Add reordered and concurrent replay tests.

The unconsumed inbox also remains unlimited in aggregate. The revised §2.2 explicitly includes it in claims, so the claim is still sensitive to a large backlog of signals.

### 2. High — A deferred read can fail after the invocation has settled

**New regression in Batch D. Release blocker.**

`WorkflowContext.cs:223–246,292–309,505–506,621–640,1097–1112`  
`IWorkflowStore.cs:226–231`

Spec 24 §2.2 requires a missing deferred value or lost ownership to end the activation as a store fault.

1. Replay starts a saved step whose value needs an asynchronous read.
2. A parallel branch reaches an unanswered event wait.
3. The wait sets the latch.
4. The drain finds no running step bodies. The pending read is absent from `_inflight`.
5. The invocation returns `Park`.
6. The read subsequently reports a missing value. `Fatal` arrives too late.

I reproduced `Park` while the read was still outstanding, then completed the read with an empty dictionary.

The same problem affects consumed messages, group members and child results.

**Smallest fix:** Track finite store-read operations through response validation and fault publication. Drain them before choosing an outcome. Do not await the deliberately incomplete tasks used for suspension.

### 3. Medium — Deferred reads have a weaker ownership check

**New Batch D gap.**

`src/Runwick.Testing/MemoryWorkflowStore.cs:132–139,232–239,417–425`  
`src/Runwick.Postgres/Store/PgWorkflowStore.cs:371–389`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.cs:377–396`  
`src/Runwick.Redis/Store/RedisWorkflowStore.cs:847–850,869–875`

I killed an attempt in the memory store, then requested its saved result before another attempt claimed the run. The read returned the value. The ordinary write fence rejects that same attempt.

Production reads check the run owner, but do not check whether the activation job still holds a live lease. An expired owner can therefore keep obtaining previously deferred values until ownership changes.

The production stores do protect against replacement of the run owner during the relevant snapshot or guarded read. The remaining issue is the interval before replacement.

**Smallest fix:** Share the non-mutating ownership predicate between reads and writes, including the dead-attempt check in memory and the live activation check in production.

**Confidence:** High for the harness and missing lease predicates, medium for the intended production read guarantee because §2.3 explicitly specifies the stronger fence for writes.

### 4. Medium — History telemetry omits the new reads

`WorkflowActivationHandler.cs:55,204–206`  
`WorkflowContext.cs:621,1101`  
`WorkflowTelemetry.cs:165–182`

The claim now reports much smaller byte counts. A subsequent 4 MiB read of step results records neither its bytes nor its duration.

This makes the history instruments in `docs/spec/18-telemetry.md:165–166` understate actual replay costs.

**Smallest fix:** Instrument the shared deferred-read path, including failed reads and grouped message fetches.

### 5. Low — Duplicated deferred-read handling

`WorkflowContext.cs:619–641,1097–1113`

The ordinary value path and group path separately implement fetching, missing-value checks and fatal exception handling. The distinction makes it easier to fix draining or telemetry in only one path.

**Smallest fix:** Extract a checked batch-read helper used by both paths.

## Spec and replay correctness

### 6. High — Removed approvals can still allow new effects

**Re-engine 10 — Partial. Release blocker.**

`WorkflowContext.cs:164–175,259–269,528–550,1293–1317`

The original serial approval followed by child dispatch is fixed. The return check for a removed wait after a wide join is also fixed.

However, `Overdue()` still excludes waits with 16 recorded dependencies before an effect starts.

I saved 16 joined steps followed by an approval, then replayed replacement code without that approval.

| Replacement code | Outcome | Effect |
|---|---|---|
| Return immediately | `NeedsAttention` | None |
| Execute a new step | `NeedsAttention` | Body ran once |
| Start a child job | `Park` | Child staged |

The second case detects the mismatch after the effect. The third authorizes the child.

Exactly 16 dependencies also trigger the exemption even when nothing was truncated.

A separate probe reproduced child staging with fewer dependencies when a saved prerequisite's deferred read was outstanding.

**Smallest fix:** Distinguish genuinely truncated dependency lists from complete lists of length 16. Require safe admission when outstanding replay reads or incomplete dependency information prevent establishing whether a required operation was skipped.

#### Case 10b — Reordering saved serial steps

**I accept the rejection of this subfinding.**

`docs/spec/24-workflows.md:85–88`

I reproduced reversed saved serial steps completing without executing either body.

The reasoning in §2.4 is sound for the current identity model. Recorded results are identified by operation identity and digest. A global replay-order comparison cannot reliably distinguish reordered serial code from unchanged parallel branches whose completion order changed.

Enforcing serial ordering would require stronger causal information. Accepting reordered saved values does not justify admitting new effects past omitted approvals.

### 7. High — Cancellation during the pending save leaves a phantom compensation target

**Re-engine 11 — Partial. Release blocker.**

`WorkflowContext.cs:678–689,729–745`

The queued-body fix works. The remaining window is between the two abandonment checks.

1. A compensatable step obtains a body permit.
2. Its first abandonment check passes.
3. Its pending checkpoint begins saving.
4. The invocation is abandoned while that save is outstanding.
5. The save completes.
6. The second check prevents body entry.

My probe returned `Abandoned` with **zero body entries and one pending checkpoint**.

That checkpoint represents an effect known never to have started, yet it remains eligible for operator compensation. This contradicts §8.

**Smallest fix:** When abandonment prevents first entry, retire the pending record created by this invocation under the ownership fence. Preserve previously existing pending records whose effects remain uncertain.

### 8. High — A resolved retry disappears from replay validation

**Re-engine 15 — Partial.**

`WorkflowContext.cs:93–98,470–471,659–675`  
`src/Runwick.Testing/MemoryWorkflowStore.cs:378`

An open parked retry is now checked correctly. However, the timer claim marks the retry resolved before the handler runs.

A non-compensatable step still has no final step row at that point. Replacement code can rename or remove it without encountering the saved retry.

| Retry state | Renamed step outcome | Body calls |
|---|---|---:|
| Open | `NeedsAttention` | 0 |
| Resolved by timer | `Completed` | 1 |

I reproduced both outcomes.

The second case respects the elapsed delay but abandons the original unfinished operation and its attempt history.

**Smallest fix:** Preserve the latest unresolved logical step identity through timer resolution until a subsequent attempt or terminal checkpoint supersedes it.

### 9. High — The callback barrier can leave newly queued bodies undrained

**Re-engine 18's original throwing-callback case is fixed. New adjacent defect.**

`WorkflowContext.cs:223–232,292–309,513–521`  
`HandlerPump.cs:89–95`

The runner drains bodies before establishing its callback barrier.

A handler posts a callback and returns. The callback starts a durable step after the first drain has completed. The barrier then completes without repeating the body drain.

I reproduced a `Completed` invocation while the posted step's body remained blocked and its checkpoint count was zero.

A crash at that point can lose the checkpoint for work initiated before settlement.

**Smallest fix:** Establish a stable completion boundary across both pump callbacks and admitted durable operations. Repeat the drain when processing queued callbacks adds new work, or explicitly refuse late admission.

### 10. Medium — Paused timers still disappear from wait-duration metrics

**Re-engine 8 — Partial.**

`WorkflowTelemetry.cs:40–55`  
`src/Runwick.Testing/MemoryWorkflowStore.cs:378–391,408–412`  
`src/Runwick.Postgres/Store/PgWorkflowStore.cs:290–327,358–360`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.cs:295–332,363–365`  
`src/Runwick.Redis/Store/RedisWorkflowStore.cs:776–786,810–812`

The explicit wake IDs fix the timestamp-equality problem.

However, when a timer fires during a pause, the store resolves its wait and returns before adding the timer ID to the fresh claim's wake list. Resume creates an activation without the original timer ID.

I reproduced a resolved timer with an empty `Woke` list on resume in the harness.

**Smallest fix:** Persist the timer ID when resolving the wait, before the paused return. Let the next fresh claim consume it once.

### 11. High — SQLite still samples the lease clock before checkpoint serialization

**Re-engine 3 — Partial.**

`src/Runwick.Sqlite/Store/SqliteWorkflowStore.Steps.cs:41–44`  
`src/Runwick.Sqlite/Store/SqliteWorkflowStore.cs:20–23,465–473`  
`WorkflowContext.cs:701–720`

SQLite now samples the clock after the business body, fixing the original long-body case.

It still constructs `tx` before invoking `step.Checkpoint`. That callback serializes the result through application-defined properties and converters. A slow serialization can cross lease expiry while the eventual fence compares against the earlier timestamp.

**Smallest fix:** Construct the checkpoint first, then sample the clock immediately before `SaveStep`.

PostgreSQL's separate lock and live-job check addresses the previously reported contention case.

**Confidence:** High from source inspection. I did not run a provider-level timing probe.

## Chunked purge

Two new Redis issues surfaced while checking the engine's retention dependencies.

### 12. High — An empty scan page can permanently strand expired history

`src/Runwick.Redis/Store/RedisWorkflowStore.Management.cs:823–830,869–874`  
`src/Runwick.Redis/Lua/ops/wf_read.lua:44–45`

The purge repeatedly starts `HSCAN` at cursor zero. An empty page is treated as proof that the hash is empty.

Redis permits an empty page with a nonzero continuation cursor. See the [Redis scan guarantees](https://redis.io/docs/latest/commands/scan/#number-of-elements-returned-at-every-scan-call).

After earlier chunks delete many fields, an empty first page can leave remaining fields undiscovered. The purge can then remove the run from its purge index, leaving those records behind indefinitely.

**Smallest fix:** Follow the returned cursor through empty pages until reaching zero. Verify the record hashes are empty before removing the purge marker.

### 13. Medium — Redis purge deletes attributes that must survive expiry

`src/Runwick.Redis/Store/RedisWorkflowStore.Management.cs:748,814–855`  
`src/Runwick.Redis/Store/RedisWorkflowStore.Control.cs:558–566`

The new `DetailParts` includes `a`, the attribute hash. The preceding implementation excluded it.

A completed run expires, the purge deletes its attributes, and a later attribute lookup rejects the run because its stored attributes are gone. The attribute index entries remain.

Spec 24 §17.6 explicitly preserves attributes.

**Smallest fix:** Remove `a` from `DetailParts` and add a post-expiry attribute lookup test.

I did not find a corresponding engine-facing deletion issue in the SQL chunk implementations.

## Re-check disposition

The following table covers all 21 numbered findings from `re-engine.md`. Severity refers to the original finding. Fixed items require no additional correction for their original sequences.

| # | Severity | Status | Evidence |
|---|---|---|---|
| 1 | High | Fixed | `PgWorkflowStore.Steps.cs:118–123`, `SqliteWorkflowStore.Steps.cs:100–102`. A rolled-back transaction leaving only a pending row fails commit verification. |
| 2 | High | Fixed | `WorkflowContext.cs:360–376`. An unresolved commit supersedes an earlier ordinary parallel fault. Both exception-order tests passed. |
| 3 | High | Partial | PostgreSQL locks before checking the lease. SQLite still samples before result serialization. See finding 11. |
| 4 | High | Fixed | `WorkflowContext.cs:1279–1283`, `WorkflowStartIntent.cs:25–27`. Oversized child and start-intent inputs encounter bounded serialization. |
| 5 | High | Fixed | `WorkflowControl.cs:193–208`, provider control files at PostgreSQL `248`, SQLite `247`, Redis `267`. Fork preserves the authorized destination queue. |
| 6 | Medium | Fixed | `WorkflowDefinition.cs:323–341` and the fork implementations above. Canonical property order and matching start fingerprints are implemented. |
| 7 | High | Partial | Metadata claims work. Replay can accumulate nearly the entire result history again. See finding 1. |
| 8 | Medium | Partial | Explicit wake identities work except for paused timers. See finding 10. |
| 9 | High | Fixed | `HandlerPump.cs:73–85`, `WorkflowContext.cs:133–156`. The asymmetric `A → C` alongside unfinished B replay passes, including my delayed-read probe. |
| 10 | High | Partial | Ordinary child admission and wide-join return checks work. Wide-join effect admission remains unsafe. See finding 6. |
| 11 | High | Partial | Queued bodies stop correctly. Cancellation during pending persistence leaves a phantom target. See finding 7. |
| 12 | High | Fixed | `WorkflowContext.cs:486–495`, `ManagementSession.Workflows.cs:716–721`. Compensated or older-generation pending identities refuse execution. Preview includes eligible pending effects. |
| 13 | High | Fixed | Provider control files at PostgreSQL `460–463`, SQLite `449`, Redis `457`. A pending step before the proposed cut blocks inheritance. |
| 14 | High | Fixed | `WorkflowContext.cs:1353–1365`. Fresh unawaited refund bodies finish before the undo marker. Deferred replay reads remain subject to finding 2. |
| 15 | High | Partial | Open retry removal is detected. Timer-resolved retry removal escapes validation. See finding 8. |
| 16 | Medium | Fixed | `WorkflowContext.cs:1076–1081`. Group digests pair each address with its type and permit equivalent reordering. |
| 17 | Medium | Fixed | `WorkflowDefinition.cs:178–185`, `WorkflowActivationHandler.cs:88–90`. Incompatible newest-version result types are rejected before creation. |
| 18 | High | Fixed | `HandlerPump.cs:89–95`, `WorkflowContext.cs:229`. Immediately posted throwing callbacks fault the invocation. See finding 9 for newly admitted work. |
| 19 | Medium | Partial, deferred | `WorkflowContext.cs:125–155`. The shared delivery frontier still approximates dependencies after a crash. |
| 20 | Medium | Fixed | `MemoryWorkflowStore.cs:293–305,505–508`. Abandonment retires open waits and parking checks the deadline. |
| 21 | Medium | Fixed | `MemoryWorkflowStore.cs:644–648`. Resending a consumed message to a successor returns `Duplicate`. |

## Intentional deferrals

| Deferred item | Severity | Release assessment and smallest fix |
|---|---|---|
| Dependency edges after a crash | Medium | **Nonblocking as a documented diagnostic limitation.** `WorkflowContext.cs:125–155`. A replayed sibling can add an incidental dependency. Track observed results per continuation before treating such edges as authoritative. |
| Frontier scanning CPU | Medium | **Nonblocking for P0–P3.** `WorkflowContext.cs:141–148,166–175`. A wide fan-out repeatedly scans growing collections. Index membership and removal, then measure maximum fan-out. The separate memory regression is blocking. |
| SQLite revision-4 job seed | Medium | **Nonblocking for base progression.** `tests/Runwick.Sqlite.Tests/SqliteWorkflowTests.cs:332–357`. The fixture now checks receipts and audit sequences but never upgrades a real pending job. Seed one and assert its survival. |
| Released-binary rehearsal | Medium | **Nonblocking for P0–P3. Complete before claiming release compatibility.** `tests/Runwick.Postgres.Tests/MigrationTests.cs:217–231`. The current client runs against temporarily adjusted metadata. Exercise an actual released producer and reader. |
| Broad Redis fault injection | Medium | **Nonblocking as a coverage deferral.** `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:571–606`. Extend interruption tests beyond signal writes through park, continuation, settlement and purge publication. The concrete purge defects above require correction independently. |
| Atomic signal binding | High | **Blocks reliable wait-specific operator signaling.** `ManagementSession.Workflows.cs:947–954`, `IWorkflowStore.cs:266–267`. A displayed approval can resolve between validation and delivery, leaving the signal available to a later wait. Pass the expected wait ID and revision into the atomic store transition. This can remain a post-base task only if that guarantee stays explicitly excluded. |

The earlier Redis count consistency and attribute pagination deferrals have been addressed in `RedisWorkflowStore.Management.cs:346–366` and `RedisWorkflowStore.Control.cs:533–569`.

## Verification and release recommendation

- All **61 existing engine and harness cases passed** in the in-memory compilation.
- Additional probes reproduced the cache growth, premature parking, phantom pending target, wide-join approval bypass, resolved-retry omission, late callback body, dead-attempt read and paused-timer metric loss.
- The provider findings are based on source inspection. I did not execute the full PostgreSQL, SQLite or Redis integration suites.
- `git diff --check` passed. The working tree remained clean. No files were edited.

**Standards:** Five findings. The most serious are unbounded replay caching and settlement before deferred reads finish.

**Spec:** Eight findings, including the two purge defects. The most serious are unauthorized progress past skipped workflow history, phantom compensation targets and premature settlement.

**Final verdict: do not advance this base to P0–P3 yet.** Fix the demonstrated replay, draining, cancellation, lease and purge defects first. The remaining performance, diagnostic and upgrade-test gaps can then be tracked explicitly through the post-base phase.