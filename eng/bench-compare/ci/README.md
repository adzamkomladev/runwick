# Queue library benchmark on GitHub Actions

Run it from **Actions → bench → Run workflow** (manual only). Inputs: `rounds` (default 3; the report shows the median)
and `scale` (default 1; use 10 for a quick smoke run that divides job counts and durations by 10).
`systems` (optional, comma-separated, e.g. `wolverine-redis,river`) runs only those libraries.

## What runs

Each of the 28 combinations below (14 libraries x 2 workloads) gets its own fresh `ubuntu-24.04` runner, so they run at
the same time and never share a CPU (GitHub starts 20 at once on a free plan; the rest follow). A last job collects everything.

| Library | Store | Workers |
|---|---|---|
| Runwick PostgreSQL / SQLite / Redis | PostgreSQL 18 / local file / Redis 8.2 | one .NET process |
| Wolverine PostgreSQL / SQLite / Redis | its own queue transport on each | one .NET process: one listener (16 or 64 parallel), or on Redis 16 or 64 stream consumers |
| BullMQ .NET (official port) | PostgreSQL 18 / Redis 8.2 | one .NET process, one Worker |
| River | PostgreSQL 18 | one Go process |
| pg-boss | PostgreSQL 18 | one Node process (batch fetch) |
| BullMQ | Redis 8.2 | one Node process |
| Laravel Horizon | Redis 8.2 | one PHP process per slot |
| Laravel for Rust (`laravel-rust`, laravel.com/rust, beta) | Redis 8.2 | one `queue:work --concurrency <slots>` process; `block_for` 5 s as its docs advise; the job also counts its own completion in Redis |
| Celery | Redis 8.2 | prefork pool, one process per slot |

Every .NET contender runs with server GC (`DOTNET_gcServer=1`), as a production worker service would.

Wolverine sends to Redis with `SendInline()`, so an enqueue counts only once Redis holds the message (its default is an
in-memory buffer); its PostgreSQL and SQLite queues are always durable. Wolverine and Celery have no bulk-enqueue call.

Every Redis library runs against the same server settings: AOF with `appendfsync always`, no RDB snapshots,
`noeviction` (Runwick's required profile). Everything else is each library's default.

Two workloads, same tests for each library:

- **normal**: a 1 KiB job that does nothing. Tests: push 1 at a time with 1 and 16 callers, bulk push 20,000,
  process a 20,000-job backlog with 16 and 64 worker slots, and steady arrivals at 100 and 500 jobs/s for 30 s.
- **cpu**: the same job doing 50,000 rounds of SHA-256 over a 1 KiB buffer (each digest written back into the first
  32 bytes; after 50,000 rounds the first 32 bytes are `164f3d9c…32ff6f`). That is about 0.1–0.5 s of one core depending
  on the language. Tests: process a 400-job backlog with 16 slots, and 4 jobs/s arriving for 60 s.
  Node libraries run every job on one core, so they fall behind here; that is how they behave by default.

## Same-host baselines (Stage 1)

`layout: same-host` runs one job per store (PostgreSQL, Redis, SQLite) on one runner. Every library of that store runs one after
another, the order reversed on even rounds, with the store container recreated before each (`run.py --systems ... --fresh-stores`,
which pins the images and the Redis profile). Targets such as "90% of River" need both libraries on one host.
Extra systems and tests in this mode:

- `writefloor-pg|redis|sqlite`: the cheapest durable 1 KiB write the store accepts, no queue code (`floor-c1`, `floor-c16`), for the cost budgets.
- `runwick-redis-tuned`: Runwick Redis with `--buffered-finish --claim-ahead 16 --claims-in-flight 2`, kept apart from the default arm.
- `enqueue-c64`, and `bulk-100` (100 items per call for every library that takes a chunk size) beside `bulk` (each library's native chunk).
- `--trace-round`: one extra `--trace` run per Runwick test, stored as `...--trace.json`, never in a median.
- `payload_bytes` (input, default 1024; `run.py --payload-bytes N`, passed as the bench's `--payload`): payload size for `runwick-*` systems
  (and their `@base` twins) only. Competitors and write floors keep their 1 KiB job, so with another size compare Runwick head with base, not with them.
- `base_ref` (input; `run.py --base-root DIR`): builds that ref too and gives every `runwick-*` system a twin `<system>@base` with the same args and a fresh store, run right
  next to it (who goes first alternates by round). The report adds **Head vs base (same runner)**: both medians, head/base, per-round ratios and min-max.
- `head_args` (input; `run.py --head-args "FLAGS"`): extra Runwick bench flags added to the head `runwick-*` systems only, in every test; `@base`
  twins and competitors never get them. The flags are recorded in the manifest (`headArgs`) and shown at the top of Head vs base. With `base_ref`
  set to the same commit this is an interleaved A/B of one flag on one runner (also for `runwick-pg-fast`, which gets its own `@base` twin):
  `gh workflow run bench.yml --ref stage7/pg-1b -f layout=same-host -f stores=postgres -f systems=runwick-pg,runwick-pg-fast -f rounds=5 -f base_ref=<same sha> -f head_args="--combined-finish-claim"`
  Runners differ in CPU and disk, so keep decisions use this ratio, never a comparison with an older run.
- `tests` (input, same-host; `run.py --tests`): select a comma-separated case list. Use `drain-w1,drain-w16,drain-w64`
  for worker settings. The one-slot drain is opt-in. Targeted paired runs trace pickup latency on both arms.

- `long_minutes` (input, same-host; `run.py --long-minutes M`): runs only the `long` test, for `runwick-*` systems (and twins). On one store,
  producers (16 calls in flight) and the default worker run together for M minutes (divided by `scale`), closed loop: no more than
  1,000 accepted jobs unfinished (bench `--mode steady --max-backlog 1000 --windows`). It reports finished/s overall and in the first and
  last 10%, p99 in both, and the largest dead-row count and size of `jobs` and `job_attempts`; Head vs base shows the overall and the
  last-10% rate. The base ref must contain this test (a base without it is reported incomplete). No trace round.

### Result contract

Every harness writes, beside its old fields, `settings` (effective settings by name), `outcome` (jobs by state **as the store holds them**,
read after the run), and for drains `readyBeforeStart` (counted before the worker starts), `progress` (`[seconds, finished]` once a second, so an
incomplete round still gives time to 50/95/99%) and `clocks` (`workerStartSeconds` and `firstClaimSeconds`, with a rate for each). It prints
`@@PHASE seed-start|seed-end|timed-start|timed-end <unix ms>` lines on stderr. `run.py` reads the process tree, the store container and the
store's own counters (PostgreSQL WAL bytes from the insert LSN; records, full-page images and transactions from the statistics views, which
flush within about a second; Redis commands, AOF size and network bytes) at each marker, so `derived.timed` holds CPU, wire, WAL and AOF per job for
the timed phase only. The older whole-run figures stay beside it.

A round is **complete** when the store agrees with the harness: every offered job accepted (add tests), or every accepted job succeeded or failed
with none left (drain, steady). Incomplete rounds are published, listed under "Incomplete rounds", and never counted in a median. Each run writes
`manifest-<first system>-<workload>.json`: Runwick commit and whether `src/` is identical to the previous release tag, library versions, store image digests and the
durability settings the store reports about itself, CPU quota and the data directory's filesystem.

## What is measured

The library's own harness (`../<library>/bench.*`) reports throughput and latency. `run.py` wraps every run and samples,
every 0.5 s:

- **App**: every process the run started (producers, workers, driver): CPU (exact total from the kernel, plus average
  and peak %), memory (PSS, so forked workers are not double counted), disk bytes.
- **Store**: the PostgreSQL or Redis container's cgroup: CPU, memory, disk bytes, and network bytes in and out
  (the bytes each library puts on the wire).

From those it derives **CPU ms per job** (app + store) and **bytes per job**. Every result also records the exact
library version that ran (for Runwick, `git describe` of the commit).

## Output

The run summary page shows every table and a bar chart per test. The `bench-report` artifact holds `report.html`
(open it in a browser: bar charts for every metric), `report.md` and `results.json`. Each `bench-<library>-<workload>`
artifact holds the raw JSON and logs of every run.

Runners can land on different CPU models; the Hosts table says which each job got. Compare within one run.

## Fairness notes

- Bulk add: Runwick on PostgreSQL sends 1,000 jobs per call in `bulk`, like River, pg-boss and BullMQ. Runwick on Redis and SQLite
  sends 100 (their real limit). `bulk-100` is 100 per call for everyone.
- Drain Jobs/s is the store-confirmed count over the worker-start clock for every library. Runwick's own figure starts at the first
  claim; that one is shown separately. A library with no worker-start figure gets a blank cell, never a figure on another clock.
- Wolverine drain stops the clock only once its store agrees: no queue rows and no inbox envelopes short of Handled (PostgreSQL,
  SQLite), or no pending or undelivered stream entries (Redis), as pg-boss waits for its table. Its SQLite run records the
  journal mode and synchronous setting as `settings.sqliteJournalMode` and `settings.sqliteSynchronous`. Wolverine uses its defaults. Runwick uses WAL/FULL by default. Pass `--sqlite-wal-normal` through `head_args` to measure the opt-in WAL/NORMAL profile.
- Steady latency does not span the same two points everywhere; the steady tables say what each library's column measures
  (for example dispatch → stored finish for Runwick, insert → completion event for River, created → handler return for pg-boss).
- BullMQ keeps only the last 1,000 finished jobs (`removeOnComplete: 1000`), so its finished count comes from worker events.
- Laravel for Rust and the per-library numbers (one runner per library, not the same-host layout) are rough.
- Warm-up differs: Wolverine sends one message before the clock starts; the others warm up their own way or not at all.

## Running one locally

```bash
python3 eng/bench-compare/ci/run.py --system river --workload cpu --rounds 1 --scale 10 --out /tmp/bench
python3 eng/bench-compare/ci/report.py /tmp/bench /tmp/bench/report
```

It expects PostgreSQL on 127.0.0.1:55499 (password `pg`) and Redis on 127.0.0.1:56392, in containers named
`bench-pg` and `bench-redis` for the store figures, and the library built as in `.github/workflows/bench.yml`.
