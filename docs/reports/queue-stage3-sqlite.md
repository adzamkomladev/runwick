# Stage 3, SQLite acceptance

27 November 2026 · SQLite WAL, synchronous FULL, database on tmpfs · [Method](queue-stage3-harness.md) · [Raw screen results](evidence/stage3/sqlite/)

## B1. Prepared bulk inserts

The candidate uses fixed 32-, 16-, 8- and 1-row insert statements on the writer connection. Seven focused tests passed, including key conflict, receipt and event parity, lost reply, rollback, and statement disposal. The full suite passed 63 of 64. Its single writer-timing failure passed on an isolated rerun.

| Callers | Batch | Control median jobs/s | Candidate median jobs/s | Paired throughput ratio | Jobs reconciled | Receipts reconciled |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 100 | 2,261 | 3,984 | 1.811 (1.628–1.886) | 30,000/30,000 | 300/300 |
| 16 | 100 | 2,814 | 5,871 | 1.968 (1.573–2.099) | 30,000/30,000 | 300/300 |

Both batch-100 workloads cleared the throughput threshold. In the single-add regression check, paired throughput was 1.076× (0.911–1.092) at one caller and 1.008× (0.681–1.593) at 16 callers. Single adds use the same path in both arms. All 12,000 single adds and receipts reconciled. B1 advances to seven-pair tmpfs and disk-backed confirmation.

### Batch size and payload checks

| Batch | Payload | Paired throughput at 1 caller | Paired throughput at 16 callers |
| ---: | --- | ---: | ---: |
| 1 | 1 KiB | 1.355× | 0.797× |
| 10 | 1 KiB | 1.257× | 1.284× |
| 32 | 1 KiB | 1.136× | 1.548× |
| 10 | 64 KiB | 0.929× | 1.191× |
| 100 | 1 KiB with 20% 64 KiB | 1.207× | 1.626× |

Each cell used five matched pairs. Batch 1 uses the existing path in both arms. The initial mixed fixture shared a payload-size counter across callers, which let concurrent batches exceed the envelope limit and led to 13 refused operations across both arms. The corrected fixture fixes the mix within each batch and ran on the later SQLite worktree binary with B2 disabled in both arms. It reconciled all 60,000 jobs and 600 receipts. The original measurements remain archived as invalid.

### Confirmation

| Storage | Workload | Paired throughput at 1 caller | Paired throughput at 16 callers |
| --- | --- | ---: | ---: |
| tmpfs, seven pairs | Batch 100 | 1.714× (1.420–2.007) | 2.220× (1.828–2.543) |
| ext4, one pair | Batch 100 | 1.433× | 1.965× |
| tmpfs, seven pairs | Single adds | 1.041× (0.918–1.693) | 0.921× (0.835–1.187) |
| ext4, one pair | Single adds | 1.168× | 1.100× |

All 115,200 jobs and 20,160 receipts reconciled across the 64 runs. The batch-100 gains reproduced on both storage classes. The 16-caller tmpfs single-add result fell below control even though neither arm invokes prepared bulk inserts. A seven-pair repeat with the same binary reached 0.982× (0.806–1.368) at 16 callers, with all 8,400 jobs and receipts reconciled.

**Decision.** Keep B1 off. The bulk improvement is consistent, but the tmpfs confirmation and repeat did not establish the required no-regression result for 16-caller single adds. Since the single-add code path is shared, the timing difference alone does not establish that the candidate caused the slowdown.

## B2. Prepared single inserts and a completed receipt write

A default-off candidate reuses prepared inserts for eligible plain single adds and writes the completed receipt after the job writes in the same transaction. Replay and deadline checks still run under the writer lock. The 15 focused SQLite tests passed, including grouping, rollback and lost-reply checks. At one caller, five matched pairs reached 1.174× throughput (1.099–1.622). The control median was 340 jobs/s and the candidate median was 400 jobs/s. All 12,000 jobs and receipts reconciled. At 16 callers, the candidate reached 1.600× (1.310–1.980). Median throughput rose from 821 to 1,247 jobs/s, and median dispatch p99 fell from 42.46 to 34.70 ms. All 12,000 jobs and receipts reconciled at 16 callers. The throughput criterion is met. The full Release suite passed all 67 tests using the repository’s normal test output layout. The first run used an isolated layout and ten peer-process tests could not find their peer assembly. The renewal sweep ran five matched pairs at each caller count with one claimed job renewed on a 5 ms cadence. All 60,000 jobs and receipts reconciled.

| Callers | Paired add throughput ratio | Median renew p99 ms, control → candidate | Median paired renew p99 ratio |
| ---: | ---: | ---: | ---: |
| 1 | 1.214× | 8.54 → 7.77 | 0.933× |
| 2 | 1.347× | 12.45 → 9.43 | 0.835× |
| 8 | 1.333× | 18.69 → 18.90 | 1.103× |
| 16 | 1.399× | 24.12 → 18.03 | 0.681× |
| 32 | 1.581× | 27.15 → 18.07 | 0.542× |

**Decision.** Keep B2 off. The candidate improved add throughput and typically lowered renewal p99. At eight callers renewal p99 increased on the paired median, so it missed the no-regression gate. At 32 callers the candidate also had a 160.54 ms p99 in one round. The existing grouping path was unchanged.
