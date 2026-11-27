# Stage 3, PostgreSQL acceptance

27 November 2026 · PostgreSQL 18, data on tmpfs · [Method](queue-stage3-harness.md) · [Raw screen results](evidence/stage3/postgres/)

## A1. Bulk profile validation

Five rounds at batch 100 for each retained size and all four schema/statistics combinations. Every run reconciled 10,000 jobs, 100 receipts and 10,000 drain completions.

| Retained jobs | Cold validation hits/job, control → composite | Warm validation hits/job, analyzed → composite | Matched cold throughput change | Matched warm throughput change | Matched warm drain p99 change |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0 | 119.48 → 4.44 | 118.60 → 4.44 | +59.46% | +61.74% | +2.79% |
| 1,000 | 168.68 → 4.00 | 3.00 → 4.00 | +108.27% | −12.64% | +8.99% |

At 1,000 retained jobs, the composite arm added about 105 WAL bytes per job. The analyzed shipped schema reduced validation hits to three per job on that fixture. At zero retained jobs the analyzed control still had 118.60 hits per job.

**Decision.** Keep the composite foreign key experimental. Warm bulk throughput at 1,000 retained jobs missed the 10% regression limit. Batch sizes 1 and 1,000 and the 200,000-retained fixture remain unmeasured.

## A2. Existing single-add grouping

| Callers | Producer slots | Payload | Paired throughput, grouping on/off | p99 ms, off → on | Groups across five on runs |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 16 | 4 | 1 KiB | 2.054× | 86.51 → 63.15 | 603 |
| 16 | 8 | 1 KiB | 1.276× | 79.28 → 110.54 | 447 |
| 16 | 16 | 1 KiB | 1.159× | 98.49 → 90.54 | 0 |
| 1 | 4 | 1 KiB | 1.094× | 33.61 → 23.00 | 0 |
| 1 | 8 | 1 KiB | 1.036× | 31.89 → 33.18 | 0 |
| 1 | 8 | 64 KiB | 1.026× | 50.60 → 44.29 | 0 |
| 32 | 8 | 1 KiB | 2.342× | 113.25 → 88.00 | 259 |
| 32 | 8 | 64 KiB | 1.446× | 159.44 → 189.69 | 248 |

All 80 runs reconciled all offered jobs and receipts, with zero group fallbacks or recorded add failures. At 16 callers with four slots the mean group contained 4.20 jobs. Median p95 improved from 68.74 to 39.57 ms. At one caller and four slots p95 was 17.24 ms ungrouped and 16.62 ms grouped.

Four slots cleared the original screen against ungrouped admission at the same slot count. The shipped configuration uses eight slots with grouping enabled. In a direct five-pair comparison with grouping enabled in both arms, four slots reached 0.870× throughput at one caller (0.739–1.067), and median p99 rose from 28.87 to 35.54 ms. Keep eight slots as the default. At 16 callers four slots reached 0.887× paired throughput (0.779–1.989). Median p95 rose from 36.59 to 42.10 ms and p99 fell from 72.78 to 62.50 ms. Four slots formed 606 groups averaging 4.17 jobs, and eight slots formed 485 groups averaging 3.49 jobs. Neither arm had a fallback or recorded add failure. All 12,000 jobs and receipts reconciled across the direct comparison.

## A3. Scalar inserts for fresh singles

The default-off candidate uses scalar inserts for the job, payload, generation and event, with the same gate and commit semantics. An eligible request writes its known receipt result up front. It corrects the receipt timestamp only when the actual decision occurs in a different millisecond. The existing dispatch function handles ineligible requests and replay on an existing receipt key.

Twenty-eight focused PostgreSQL tests passed, including historic receipt replay, both wake paths and rollback on expiry after writes. An earlier full-suite run passed 445 of 447. One failure was a historical migration fixture that assumed the previous function inventory, and the corrected fixture passed in the focused run. The event cursor failure passed when rerun in isolation with either arm. The corrected candidate-enabled full suite passed all 449 tests. At one caller, five matched pairs reached 1.216× throughput (1.070–1.312), below the required 1.25×. Median WAL fell from 4,129 to 4,090 bytes per add, and all 6,000 jobs and receipts reconciled. At 16 callers, throughput reached 1.156× (0.532–1.239), median WAL fell from 4,341 to 4,268 bytes per add, and median dispatch p99 fell from 119.79 to 98.54 ms. All 6,000 jobs and receipts reconciled at 16 callers. The candidate stays off. In a separate trace, the four domain inserts accounted for 81.5% of function WAL and receipt finalization for 5.0%. [Statement attribution](queue-stage3-postgresql-dispatch-attribution.md)
