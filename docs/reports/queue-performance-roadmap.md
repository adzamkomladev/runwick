# Runwick queue performance — findings and implementation roadmap

Decision record · 20 November 2026 · PostgreSQL and Redis · Last reviewed integration revision `1d45bc0`

**Keep strict delivery as the default. Start the Redis work by changing what a successful claim computes and returns. Start the PostgreSQL work by measuring where a full batch spends time on the integrated build. Use one pool per hot lane as the experimental baseline.** The best validated improvement for mixed Redis queues solves a different problem from the single-type BullMQ benchmark. No strict prototype in the reviewed experiments has demonstrated parity with BullMQ, River or pg-boss across the target workloads.

The public API, worker protocol and physical schema can change together. A prototype may start with a fresh store and matching clients. The compatibility obligation that matters for performance design is recovery within that version. A newly deployed worker must still resolve yesterday's accepted commands and reject yesterday's expired attempts according to its advertised contract. [Delivery semantics](../guide/delivery-semantics.md) · [Architecture and worktree review](queue-architecture-performance-review.md)

## What the comparisons establish

Historical three-round medians in jobs/s, approximately 1 KiB per job. The Redis rows use AOF with fsync on every write. The drain columns describe configured concurrency. River uses a tuned fetch cooldown and pg-boss fetches and completes batches. The protocols, retention and admission costs differ. These figures size the original gap. Use a fresh paired run on the integrated revision to judge a change. [Shootout with per-round spread and harness settings](queue-shootout.md)

| Store and library | Single add, 16 callers | Bulk add | Drain at 16 | Drain at 64 |
|---|---:|---:|---:|---:|
| PostgreSQL · Runwick | 238 | 1,048 | 152 | 368 |
| PostgreSQL · River 0.50.0 | 944 | 8,474 | 1,020 | 2,659 |
| PostgreSQL · pg-boss 12.38.0 | 735 | 9,504 | 601 | 2,082 |
| Redis · Runwick | 332 | 686 | 193 | 241 |
| Redis · BullMQ 6.7.2 | 925 | 3,081 | 875 | 1,754 |

**The .NET control changes the diagnosis.** With PostgreSQL 18, synchronous commit, 16 producers and 16 worker slots, Runwick beat Hangfire.PostgreSql 1.21.1 in all three paired runs. Median enqueue was **364 vs 147 jobs/s**, and drain to an independently observed terminal row was **151 vs 90 jobs/s**. Each arm accepted and successfully settled all 2,000 jobs. The host was shared and the timing includes worker startup. This comparison supports investigating the protocol and database work first. It cannot attribute the Go or Node gap to runtime speed. [Paired times and settings](queue-algorithm-experiments.md#hangfire-and-runwick-on-the-same-postgresql-server) · [Raw observations](evidence/queue-algorithms/hangfire-runwick.json)

**Coravel measures a different finish line.** Coravel 6.0.2 accepted 2,000 in-memory adds in 7.8 ms. Zero callbacks had completed at return. With default polling the last callback finished at 29.75 s, or at 754 ms in a separate one-second polling run. Killing the producer/worker process immediately after acceptance left zero waiting jobs on restart. A bounded local handoff can help wake a worker after durable enqueue. Returning success at the handoff changes what the application can lose. [Coravel measurements](evidence/queue-algorithms/coravel.jsonl) · [Restart observation](evidence/queue-algorithms/coravel-kill.jsonl)

## Why workers and threads stop helping

On a plain no-op job, the handler contributes very little. A strict worker needs a free local ticket, a store decision admitting the attempt, a valid ownership token and lease, and confirmation of a fenced finish before reusing the ticket. Claim and settlement can become the limiting stages while handler threads are idle. Redis serializes script execution on the primary serving the application's keys. PostgreSQL can execute concurrently, but each claim still incurs statement, lock and write costs. More outstanding requests help only while the limiting resource has capacity.

The pool experiment isolates one mechanism. At **16 total tickets**, splitting one PostgreSQL pool into four changed roughly **6 jobs per applied claim to 1.7** in every pair. The same backlog required about **3.5 times as many applied claims**. Four pools won two pairs and lost three, with median paired throughput **0.84×**. Two Redis pairs gave 0.66× and 1.08×. This establishes batch fragmentation on PostgreSQL. A CLR starvation diagnosis would require runtime counters and a trace. Long I/O-bound handlers and genuinely isolated queues deserve separate tests. [Pool topology, counters and scope](queue-algorithm-experiments.md#what-happens-when-you-split-one-pool-into-four)

## Strict implementation sequence

### 1. Measure a complete job and retain batching at fixed concurrency

Start with one hot lane, one pool and 16 slots. For each applied claim and finish record requested size, actual size, elapsed time and outcome. Time the interval between handler return and confirmed settlement, plus time waiting for a settlement I/O permit. Sample ready depth, busy slots, store CPU and runtime thread-pool queue length together. This distinguishes an empty queue, fragmented refill, slow settlement and a saturated store.

If refill is the constraint, prototype one coordinator for pools with identical admission rules. On wake, collect **currently free** tickets, issue one ordered claim up to their count, assign each admitted attempt once, then release unused tickets. Keep at most one unresolved claim per coordinator. After an ambiguous reply retry the same command ID before issuing overlapping work. Preserve per-admission policy and fairness. At low arrival rates issue the first claim immediately. Measure the cost of any subsequent coalescing delay at p99. If settlement dominates, vary the existing bounded finish batch and I/O limit separately, keeping strict tickets held until confirmation. Compare at equal aggregate slots. Keep a change only if it improves confirmed drain without starving a competing lane or increasing low-load pickup beyond the latency target. [Worker architecture and prior pipeline trials](queue-architecture-performance-review.md)

### 2. Redis, single-type queue — one encoded claim decision

**First breaking prototype.** For an ordinary claim batch, write a single immutable decision record. Store shared command and worker fields once. For each admitted item encode job ID, generation, attempt identity and token, lease deadline, revision values and ordering information needed to reproduce the decision. Make those bytes the native worker reply and decode them directly in .NET. Return the same recorded outcome on same-ID replay even if the job has advanced. A mismatched request fingerprint must still conflict. Keep payload bytes immutable and available for the required lifetime. Account for any extra payload fetch in the end-to-end result.

Run three arms. **A** is the integrated implementation. **B** changes only the reply/receipt representation. **C** adds a specialized ordinary-job transition. In C, identify an eligible job with supported policy and available budget, compute its running state once, and preserve both ordered reserve/start events, revision increments, counters and fences. Route exceptions to the general path before mutation. Preserve intent recovery across partial Redis writes and individual finish resolution across mixed outcomes. A fresh namespace allows removal of expanded legacy JSON throughout the new worker path.

The scale of the challenge is measurable. A prior tmpfs study found **1.23 ms vs 0.52 ms of Redis CPU per job** for Runwick and BullMQ, including enqueue. At the same CPU ceiling, 90% throughput translates to approximately **0.58 ms/job**, a **53% reduction**. This is a capacity estimate for that workload. For A/B/C measure Redis CPU per settled job over a full lifecycle, claim and finish calls/job, reply bytes, managed decode/GC, disk drain and both latency tails. Retire a representation that only shrinks receipts unless the storage saving justifies it independently. [Integrated CPU study](https://github.com/adzamkomladev/runwick/blob/940fc70/docs/plans/redis-stored-data-design.md) · [Existing Lua and prior fusion experiment](queue-algorithm-experiments.md#homogeneous-redis--estimate-the-budget-before-rewriting-the-engine)

### 3. Redis, mixed contracts — bound incompatible scans

Measure candidate metadata reads per admitted attempt. If handlers can have independent queue ordering, route them to dedicated queues first. If ordering requires one queue, add a sorted set per indexed lane and exact contract tuple (name, payload version, serializer profile ID and version). Use the authoritative due score and job ID ordering. On the first visit for one tuple, read matching due members within the global selector's original scan boundary, including its final-page overshoot and equal-score rank. Keep the general selector for cursors and multi-contract workers. Revalidate admission. Maintain membership and scores on every eligibility change within the existing recovery protocol.

With 1,500 incompatible entries ahead of eight compatible jobs, the real-command prototype reduced claim service cost by **4.16×** and combined claim and finish service cost by **2.68×**. There was no consistent homogeneous win. The selector matched all 21 ordered fixtures. A differential fixture matched 75 state/reply entries and recovered the same decision at 20 injected claim write boundaries. Before shipping, test a real mixed producer/worker lifecycle with retries, index memory, enqueue overhead, extra intent bytes and bounded worst-case key counts. Measure completed jobs/s and pickup p99 for rare and common types separately. [Experiment and limits](queue-algorithm-experiments.md#redis-candidate-selection--a-large-win-under-a-specific-condition) · [Prototype patch](evidence/queue-algorithms/contract-index.patch)

### 4. PostgreSQL — narrow ready membership if retained plans justify it

The keyed-claim fix already reduced sampled buffer hits **2,764 → 403** and improved paired retained drain **1.46×**. The integrated plain dispatch, claim and finish paths already use set-based operations. First rank statements by total time per settled job, buffers, WAL, lock waits and effective batch size on fresh and retained databases. If retained candidate discovery dominates, prototype Hangfire's narrow eligibility-row idea while keeping Runwick's ownership and replay checks. [Keyed-claim measurements](perf-round-2.md) · [Hangfire schema and claim algorithm](queue-algorithm-experiments.md#lessons-from-the-hangfire-source)

Give the ready table an application/job identity and a scheduling index matching the lane, priority, eligible time and job order. Carry the contract tuple where filtering requires it. Dispatch, retry and reclaim create or update membership in the same transaction that makes the generation eligible. Claim uses ordered candidates, locks and rechecks under a single consistent lock order, then removes admitted membership while recording fenced attempts. Cancellation and expiry must agree with that lock order. Explicitly test simultaneous claim/cancel and claim/reclaim before adopting a cross-table locking plan. Keep management indexes and validate listing/cleanup cost.

Compare against the **keyed integrated baseline** with fresh jobs, a future-heavy queue, and a proposed stress fixture of 100k ready and 200k retained jobs. Include concurrent listings, cancellations and retries. Measure deadlocks, rows examined per admission, WAL/job, confirmed throughput and management p99. If candidate discovery is already cheap, spend the next experiment on the measured dominant statement. Extra membership writes can make this layout slower.

### 5. Producer throughput — optimize the measured bottleneck independently

Time payload preparation, transport, statement execution and commit acknowledgement separately for single-add and bulk APIs. Sweep callers and batch size independently, beginning with 100 items per bulk call. Prior PostgreSQL trials found that increasing the batch from 100 to 1,000 at eight callers reduced throughput around 35%. Producer grouping also regressed at eight callers. River's timed bulk result used InsertMany. Its COPY path seeded drain fixtures outside the clock. If client-to-server transfer dominates, try binary COPY to transaction-local staging followed by set-based admission. Preserve the caller's transaction, original deadlines, uniqueness decisions, conflict handling and the documented result for every item. Count accepted jobs as well as batches. [Producer experiments and historical controls](queue-architecture-performance-review.md) · [River harness](../../eng/bench-compare/river/main.go)

## Experiments to retire or reopen only on new evidence

| Prior experiment | Evidence | Decision |
|---|---|---|
| Compact Redis receipts and broader stored-data packing | Claim receipts fell from 1,263 to 244 bytes/job. The broader prototype cut full AOF about 26% and CPU 9–11%, yielding roughly 1.00× disk and 1.08× tmpfs throughput. | Keep shipped savings. Test removing repeated decision/reply construction before another storage-only rewrite. |
| Direct script encoding, combined finish-and-claim, FCALL wrapper | Direct encoding yielded about 1.03× strict disk and 1.20× buffered. Combined calls and a wrapper that rebuilt per-call state failed to deliver a reliable strict win. | Require stage measurements showing the dominant work would actually disappear. |
| Skip only the intermediate Redis reserved-index writes | Claim time moved from 272 to 421 µs/job at batch eight and 648 to 404 at sixteen. The control also varied. | Compare the broader transition in step 2. Evidence for this shortcut alone is inconclusive. |
| Move PostgreSQL listing indexes to an immutable catalog | Synthetic WAL fell 15.2%. Integrated drain ratios were 0.54×, 0.91× and 1.31×. Removing the state index made one rare-state query use 1,975 buffers instead of three. | Keep the state index. Reopen a catalog split only for a retained workload with measured listing-index cost. |
| Add claim pipelines or batch receipt admission indiscriminately | Pipelined claims regressed on the set-based PG path and exposed a shutdown issue. Reordering receipt admission can change which conflict or deadline wins. | Measure batch fill first. Preserve historical per-command outcomes when composing requests. |

[Worktree and prior-art audit](queue-architecture-performance-review.md) · [Prototype measurements and reproduction commands](queue-algorithm-experiments.md#reproduction) · [Remaining experiment ledger](../plans/perf-plan-2-remaining.md)

## What relaxing each guarantee buys

Keep these as independently named, opt-in experiments. Strict delivery allows handler re-execution. External side effects still need destination idempotency or a shared transaction. Fencing protects settlement against a stale attempt.

| Change | Measured benefit or current evidence | Observable consequence |
|---|---|---|
| Bounded buffered finish | Earlier PostgreSQL 16-worker median **1.18×** across five pairs. | A local slot starts another job while settlement is outstanding. Remote leases and permits remain held. More handlers that already returned can run again after worker loss. |
| Redis AOF every second | Earlier pairs gave about **1.5× drain**, **1.16–1.35× enqueue**. Compare with BullMQ on the same setting. | An OS or power failure can lose recent acknowledged adds or finishes. A lost finish can lead to another invocation. Killing only Redis does not test power-loss durability. |
| Longer leases and fewer renewals | Five-minute lease with 90-second renewals used about one sixth the renew commands in a fake-clock test. | Crash reclaim can take longer. Jobs ending before first renewal obtain no renewal saving. |
| Shorter command replay window | An unlogged PG receipt probe saved **8–12% WAL** with inconsistent throughput. A shortened-window protocol has no measured speedup. | After expiry an ambiguous add may already have committed. Trying again can create a duplicate, and the historical result may be unavailable. |
| Lean lifecycle history | Removing PG event inserts/indexes saved about **17% WAL**, with no consistent drain improvement. | Audit reconstruction and event feed completeness change. An asynchronous feed needs a durable source if loss is unacceptable. |
| Volatile acceptance | Coravel demonstrates millisecond-scale admission of 2,000 local items. | A restart can discard the entire accepted backlog. Use only for work the application can regenerate. |

[Relaxed-profile studies](queue-architecture-performance-review.md#what-changes-if-guarantees-are-relaxed) · [Buffered finish results](perf-round-2.md) · [Coravel crash fixture](evidence/queue-algorithms/coravel-kill.jsonl)

## Scorecard for deciding what ships

1. **Define the clocks.** Capture offered, accepted, handler start, handler return and confirmed terminal state. Report single-add and bulk acceptance separately, confirmed drain jobs/s, enqueue and pickup p95/p99, rejected/unknown outcomes, unique invocations and persisted successes. Publish offered versus achieved steady-state rate so producer backpressure is visible.
2. **Establish a reproducible baseline.** Pin revision, client/store versions, worker topology, payload, retention, durability and hardware. Alternate at least five warm paired runs on a quiet host. Start with 1 KiB no-op jobs at 1, 16 and 64 slots, both prefilled drain and open-loop 100/500 offered jobs/s. Include a sustained run through cleanup. Repeat relevant arms with real handler durations, mixed contracts, policies and retained history. Publish pair ratios and spread.
3. **Name the scarce resource.** Record client and store CPU/settled job, Redis reply and AOF bytes or PostgreSQL WAL and buffers, effective claim/finish sizes, slot and permit waits, and oldest unsettled lease margin. Compare each candidate to its own control. Apply a microbenchmark improvement only to the share of the lifecycle that it affects.
4. **Prove failure behavior.** Lose the reply after commit and retry the same ID and fingerprint. Retry with a different fingerprint. Kill a worker between handler return and durable finish. Race stale settlement with reclaim. Interrupt store writes at recoverable boundaries and reopen. Reconcile jobs, historical outcomes, fences, scopes, fairness and event order against the strict baseline. Run these checks on mixed-success batches as well as ordinary jobs.
5. **Use explicit acceptance criteria.** The Redis parity target is **at least 90% of matched BullMQ throughput** with enqueue and pickup p95/p99 each **at most 1.10×** the corresponding BullMQ value. Publish separate PostgreSQL ratios against tuned River and batched pg-boss. Using the same 90%/1.10× thresholds for each would be a proposed PostgreSQL goal. A strict candidate can earn an incremental release through a repeatable improvement on its stated workload with intact recovery and acceptable tails. Reserve a parity claim for an actual matched comparison.

**First implementation decision:** fund the Redis native claim reply A/B and the PostgreSQL batch/statement trace. Fund the contract index independently for a demonstrated incompatible backlog. Let the PostgreSQL trace decide between refill coordination, settlement work and a narrow ready table. This sequence gives each change a workload where it can succeed, a baseline it must beat and a failure test it must pass. [Performance acceptance plan](../architecture/performance-acceptance-plan.md) · [Full architecture review](queue-architecture-performance-review.md) · [Algorithm experiments and .NET benchmarks](queue-algorithm-experiments.md)
