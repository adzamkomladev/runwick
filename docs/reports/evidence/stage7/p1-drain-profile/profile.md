# Drain profile, PostgreSQL: claim and finish

Shared 8-core VM, not the reference host; load 2.4 to 10 from other sessions (`runs-summary.txt`). 20,000 jobs of 1 KiB. Fast = `--claim-ahead 32 --claims-in-flight 2`.

| | 16 slots | 16 fast | 1 slot |
|---|---:|---:|---:|
| Jobs/s, clean runs | 557 to 632 | 1,586 | 93 to 109 |
| Jobs per claim / per finish call | 8.4 / 21 | 16 / 30 | 1 / 3.4 |
| Round trips per job | 0.34 | 0.20 | 2.7 |
| Claim transaction, ms | 12.2 | 22.7 | 9.5 |
| Time with a claim in flight | 83% | 93% (1.6 at once) | 77% |
| Server CPU, µs/job | 1,700 to 1,860 | 1,280 | 8,500 to 10,500 |

**Round trips.** Each claim and finish is one transaction, two trips: BEGIN + guard + call, then COMMIT. No renew, poll or notify trip occurred.

**Server, 16 slots (function self time, µs/job).** Claim body and wrapper 625, receipts 355, finish bodies 371, plan guard 118, gate/finalize/other 194. Row writes per job: 11 (events 3, attempt 1+2, receipt 1+1, job 2, generation 1). Backend CPU (perf): CHECKs 12.5%, index inserts 11.4%, executor start 9.8%, commit 6.1% (deferred triggers 4.6%), plan cache 5.4%, JSON build 3.7%, WAL flush 0.6%.

**Client.** 900 to 2,300 µs/job, 1.2 to 1.4 cores at every rate, even at 1 slot: pool workers 0.6 (spin, futex), JIT 0.4 early on. Real work about 250 µs/job; GC pause ~100; 58 KB allocated per job.

**Where it waits (16 slots).** Rate = jobs per claim ÷ claim cycle = 8.34 ÷ (12.2 + 2.5 ms) = 568/s, matching the 562 measured. Claims run one at a time and slots wait for them; finishes settle in the background.

| Remove | Rate |
|---|---:|
| 2.5 ms client turn-around between claims | 684 (+21%) |
| COMMIT trip of the claim, 1.4 ms | 629 (+11%) |
| Claim server work, 25% less | 642 (+13%) |
| Finish wait | 568 (0%) |
| Claims overlapped (fast args, measured) | 1,586 (+180%) |

**Three largest removable costs, µs/job at 16 slots.**

| Cost | µs | Rows 5 to 8 |
|---|---:|---|
| Claim cycle outside the SQL (transport, COMMIT trip, turn-around) | 750 | none (worker side) |
| Claim SQL (2 event inserts, attempt, job and generation writes, receipt JSON) | 870 | 7 (events), 8 (index entries), 5 (payload read only) |
| Receipts (insert + update per finished job) | 355 | 6 |

Touched by no row: the plan guard (0.7 ms per call, 118 µs/job; its 15-table size check likely runs on every call, since connections idle longer than its 50 ms timer) and CHECK evaluation (~230).

Why rows 2 to 4 gave at most 5%: server work is about 60% of the claim transaction and claims are serial, so a 10% server saving moves the rate about 5%.
