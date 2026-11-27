# Stage 3 acceptance harness

27 November 2026 · [Throughput engineering plan](../plans/queue-throughput-engineering-plan.md#stage-3--improve-job-acceptance) · [Raw control runs](evidence/stage3/harness/)

The Stage 3 mode measures the public dispatch API on a fresh fixture per arm. The driver alternates arm order and waits for 80% host CPU idle before starting each run. After timing, the workload checks that the returned job IDs are distinct and present in the store and resolves each operation to compare the stored receipt with the original reply. Each batch counts as one operation receipt, and each item counts as one job. Refusals and other failures are included in the offered totals.

| Control, batch 100 and one caller | CPU idle before run | Jobs reconciled | Receipts reconciled | Jobs/s | Stage 2 public-batch range, jobs/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 81% | 1,500/1,500 | 15/15 | 1,942 | 1,639–1,995 |
| Redis | 87% | 1,500/1,500 | 15/15 | 3,290 | 2,497–4,421 |
| SQLite | 83% | 1,500/1,500 | 15/15 | 1,915 | 2,412–3,258 |
| SQLite, 30 measured batches | 91% | 3,000/3,000 | 30/30 | 1,978 | 2,412–3,258 |

PostgreSQL and Redis fell within the previous public-batch range. Both SQLite smoke rates fell below it. The Stage 3 fixture warms the public batch path with 20 batches and measures it on a fresh fixture per arm. The Stage 2 fixture warmed with one batch and rotated other workloads through the same fixture. The SQLite rows verify the harness counts. Establish any performance decision from matched Stage 3 controls on this host. [Stage 2 results](queue-stage2-overview.md)

Build the workloads with `dotnet build tests/Runwick.Workloads -c Release`. For PostgreSQL or Redis, start the dedicated benchmark container with the profile in `eng/bench-compare/ci/run.py`. The workloads reset the benchmark PostgreSQL database or flush the benchmark Redis instance.

```bash
python3 eng/bench-compare/stage2.py concurrent --store postgres \
  --out /tmp/runwick-pg-grouping --store-tmpfs --fast-path pg-no-group \
  --producer-calls 8 --callers 1,16 --rounds 5
```

The driver prints the A/B table and writes per-arm JSON and logs. In this example the control uses the shipped grouping setting and the candidate disables it. For bulk workloads use `dispatch`, with `--batch 100` by default. `--fast-path off` runs the control alone.

Use `--renew-every-ms 5` to renew one claimed warmup job during a producer run. The report counts completed renewals and shows renewal p99. The workload keeps the same renewal cadence for both arms. Use `--workloads-dll` to pin both arms to a prebuilt workload while development continues in the worktree.

For PostgreSQL `--fast-path pg-four-slots --producer-calls 8` compares the eight-slot default to four slots with grouping enabled in both arms. Results record the common control setting as `producerCalls` and the actual setting in each arm as `effectiveProducerCalls`.
