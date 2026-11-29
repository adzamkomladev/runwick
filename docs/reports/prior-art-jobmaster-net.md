# Prior art: what JobMaster.NET does for throughput and ingestion

Source read: [hugoj0s3/jobmaster-net](https://github.com/hugoj0s3/jobmaster-net) at `12b3039` (2026-11-29), MIT licence. Only the code and README were read; none of their benchmarks were rerun here.

## Their numbers and what they actually measure

From their README (AWS, 40 workers with 30 slots each, jobs that take 300–750 ms):

| Backend | Scheduling | End to end |
|---|---:|---:|
| PostgreSQL only | 5.8k jobs/s | 628 jobs/s |
| PostgreSQL, steady paced traffic, 10 workers | 29.2k jobs/s | — |
| RavenDB + NATS JetStream | 19.9–23.2k jobs/s | ~620 jobs/s |

Our own numbers are PostgreSQL single add at 16 callers: **238 jobs/s**, bulk add **1,048** ([roadmap](queue-performance-roadmap.md)). Don't put the two sets side by side. The test shapes are different:

- **"Scheduling" stops earlier than our "accepted".** A schedule call returns once one row is committed to a narrow staging table. At that point the job isn't in their main jobs table yet: it can't be listed, it has no uniqueness check and it hasn't been placed in a queue. A background step moves it later.
- **Their end-to-end figure is limited by how long the handlers take,** not by the queue. 1,200 slots × ~0.5 s per job is ~2,300 jobs/s at most, and they reach ~630. On this path they don't beat us by much, if at all.

So the useful lessons are about **ingestion**. Their execution path doesn't have one to offer.

## How their ingestion works

1. **Accept into a narrow inbox.** `ScheduleAsync` chooses a bucket in memory, serialises the whole job to JSON and runs one `INSERT` into `message_dispatcher (bucket, message_id, payload, ref_time, correlation_id, enqueued_at)` inside its own short transaction. Nothing else is written: no job row, events, receipt or generation. ([SqlRawMessagesDispatcherRepositoryBase.cs](https://github.com/hugoj0s3/jobmaster-net/blob/12b3039/src/StorageProviders/JobMaster.SqlBase/Agents/SqlRawMessagesDispatcherRepositoryBase.cs))
2. **Admit in batches later.** For each bucket, a runner leases up to `BucketBufferSize` inbox rows (`FOR UPDATE SKIP LOCKED`, lease set by the database clock). It bulk-inserts them into the main jobs table 50 at a time with *insert if not exists* on a job id the client generated, then acks (deletes) the inbox rows. If a lease runs out, the batch is processed again, and the id-keyed insert turns that into a no-op. After 5 leases a message moves to a "terminated" bucket so someone can inspect it. ([PollingSavePendingJobsRunner.cs](https://github.com/hugoj0s3/jobmaster-net/blob/12b3039/src/JobMaster/Sdk/Background/Runners/SavePendingJobs/PollingSavePendingJobsRunner.cs), [JobSavePendingOperation.cs](https://github.com/hugoj0s3/jobmaster-net/blob/12b3039/src/JobMaster/Sdk/Abstractions/Background/SavePendingJobs/JobSavePendingOperation.cs))
3. **Hand work to the local worker.** When the worker running that admission step has free capacity and the job is due soon, it assigns the job to its *own* bucket and starts it from memory. No processing row is written and no claim query runs.
4. **Keep future jobs out of the hot path.** A job due later than `TransientThreshold` (5 min by default) is held only in the main table. A coordinator moves it into a bucket when it gets close to its due time.
5. **Give each bucket one owner.** Each bucket belongs to one worker, and every pull is `WHERE bucket_address_id = @mine`, so workers never compete for the same rows. The price is a lot of extra machinery: lost-bucket detection, reassignment, drain workers, deadline sweeps and migration runners (around 20 background runners, [runners.md](https://github.com/hugoj0s3/jobmaster-net/blob/12b3039/src/JobMaster/Sdk/Background/Runners/runners.md)).
6. **Cancellation before admission** inserts a cancelled row with the same insert-if-not-exists. When the staged copy arrives later, it sees a duplicate and is dropped.
7. **Cap in-flight work per connection.** A semaphore allows 10 scheduling statements at a time per transport connection. If a caller waits more than 500 ms, it runs anyway after a 50–250 ms random delay.

What they did **not** optimise: finishing a job is a single-row update throttled to 5 at a time. Status writes while jobs are being started are batched every 5–15 s with a random spread. Our set-based `FinishMany` is already ahead here.

## What we can take, in priority order

### 1. Benchmark our own outbox as an ingestion path (no new code)

`Runwick.Outbox.Postgres` already does steps 1–2: stage an unchanging intent in a narrow table, then a relay dispatches it in batches. Today it is sold only as a way to enqueue inside a transaction. Add one bench arm: *stage in the outbox in its own transaction, with the relay running*. Measure two things separately:
- how many stages per second are accepted, and
- how quickly jobs reach the dispatched state.

That puts a number on JobMaster's main idea for us before we design anything. If staging is much faster than direct single add and the relay keeps up, the next steps are worth doing. If the relay becomes the bottleneck, the idea only moves the cost somewhere else.

### 2. Make retried single adds safe with an insert-if-not-exists on a client id

JobMaster makes "retrying is safe" cheap: the client generates the job id, and inserting it again is a no-op. Our command receipt does more than that. It replays the original result and covers uniqueness and deadline outcomes. For a **plain** add (no unique key, no custom deadline) the id alone could serve as the receipt. This belongs in the "relaxing a guarantee" table of the [roadmap](queue-performance-roadmap.md#what-relaxing-each-guarantee-buys). The cost to record: after the receipt window, a retried add would return "already exists" instead of the original reply.

### 3. Hand off locally after durable admission

The roadmap already lists "bounded local handoff after durable enqueue". JobMaster shows how far it can go: the process that admits a job also starts it, with no ready row and no claim. For us the ownership and fencing records still have to be written. What a handoff saves is the *claim query and the polling delay*, not the attempt row. It is worth trying only after item 1 shows whether batched admission is the shape we want.

### 4. Confirmation for roadmap item 4 (narrow ready set)

Their 5-minute cut-off is the same instinct as our "narrow ready membership": only jobs due soon pay for hot indexes. This is not new evidence, but it is a second system that chose this design.

### Not worth copying

- **One owner per bucket.** It removes claim contention, but it needs a whole failure-recovery subsystem. Our pool-split test showed that splitting fragments batches (6 → 1.7 jobs per claim). Their design avoids that only because one owner pulls large batches. We get large batches more cheaply from the set-based claim we already have.
- **Their finish path and the semaphore.** Their finish path is slower than ours. The semaphore is just a cap on concurrency. Our earlier producer-grouping trials regressed at 8 callers, so a cap needs its own evidence first.
- **A separate transport store (NATS).** It gave their biggest scheduling number, but it means operating a second store. For us the equivalent would be "Redis accepts, PostgreSQL keeps the record", which is a product decision, not a performance tweak.

## Guarantees given up to get their scheduling number

- A job that was accepted can't yet be read, listed or found by a unique-key check. Uniqueness can only be decided at admission, so the caller can't get a "duplicate" answer back when it adds the job.
- Admission order between buckets isn't guaranteed. Messages that keep failing go to a dead bucket, and someone has to look at them.
- Acceptance is still durable (a committed row), so this is not the Coravel case, where a restart loses accepted jobs.
