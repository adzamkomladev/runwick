# SQLite per-call profile

Stage 7 Phase 3, 2026-12-07. Release build at `70a70e6f` on a shared eight-CPU Linux host with local disk and SQLite 3.53.3. The trace and perf passes ran separately. The [summarized traces](results.json) retain the settings, accepted and finished counts, and load before and after each run.

The instrumented pass used `Runwick.Workloads.dll bench --store sqlite --payload 1024 --trace --sqlite-profile-statements`. It used 9,000 single adds at one caller, 30,000 at 16 callers, 100,000 bulk jobs at 100 per call, and a 24,000-job drain at 16 worker slots. Single adds warmed with 300 jobs. Two shorter enqueue runs profiled `--sqlite-wal-normal` at 1 and 16 callers. SQLite's native profile reports statement wall time and includes warm-up statements for enqueue. The percentages divide that time by the timed window, so they slightly overstate the share when warm-up contributes.

A separate process repeated each FULL workload with `perf record -F 999 -g` for seven seconds, starting two seconds into the timed window. It used `DOTNET_PerfMapEnabled=3`, `DOTNET_ReadyToRun=0`, and `DOTNET_EnableWriteXorExecute=0`. The JSON reports cycle-weighted inclusive samples. The synchronization sample bucket covers all futex waits, wakes and scheduler yields on Runwick's threads.

| Workload | Jobs/s | Native COMMIT share | Receipt update and final check | Store and application gate reads |
|---|---:|---:|---:|---:|
| FULL, single, 1 caller | 116 | 67.1% | 0.5% | 0.7% |
| FULL, single, 16 callers | 653 | 41.7% | 2.1% | 1.6% |
| FULL, batch 100 | 2,213 | 32.5% | 0.3% | 0.1% |
| FULL, drain, 16 slots | 441 | 51.8% | 1.1% | 0.5% |
| NORMAL, single, 1 caller | 571 | 16.0% | 1.2% | 2.0% |
| NORMAL, single, 16 callers | 1,340 | 9.6% | 2.3% | 2.0% |

These rows answer where time went on this host. Load and run sizes differ between FULL and NORMAL. The paired CI run measures the speed difference.

Two additional 12,000-job FULL drains counted how often the next item at the writer queue head was another FinishMany when the writer dequeued a FinishMany. Both drains reconciled all 12,000 accepted jobs. The 16-slot run saw zero adjacent calls across 489 batches. The 64-slot run saw three across 375 batches. The probe counted only calls eligible for immediate grouping, with no delay added to accumulate work. It was removed after measurement.

The single-add CPU samples assigned at most 0.9% to the receipt update and final-check frames together, and at most 2% to the gate reads. Those two cuts fall below the plan's performance threshold on the measured paths. Finish batches already average about 25 or 32 jobs in the two probe runs. Immediate grouping across calls has too few opportunities to make a material difference there.
