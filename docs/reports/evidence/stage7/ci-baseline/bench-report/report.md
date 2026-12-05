# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg", "writefloor-sqlite", "writefloor-redis"]
  y-axis "jobs/s" 0 --> 4903
  bar [4227.4, 4052.9, 4457.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 3,943–4,287 | 4,227 | 237 | – | – | 0.40 | 1,198 | – |
| Floor: one INSERT (SQLite FULL) | 5 | 2,584–4,225 | 4,053 | 247 | – | – | 0.12 | – | – |
| Floor: one XADD (Redis AOF always) | 5 | 4,119–4,579 | 4,457 | 224 | – | – | 0.32 | – | 0.99 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg", "writefloor-sqlite", "writefloor-redis"]
  y-axis "jobs/s" 0 --> 39640
  bar [14037.7, 4264.4, 36036.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 13,946–14,548 | 14,038 | 71.2 | – | – | 0.20 | 1,212 | – |
| Floor: one INSERT (SQLite FULL) | 5 | 2,881–4,467 | 4,264 | 234 | – | – | 0.08 | – | – |
| Floor: one XADD (Redis AOF always) | 5 | 31,600–39,104 | 36,037 | 27.7 | – | – | 0.05 | – | 0.98 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 3592
  bar [516.8, 512.5, 773.3, 1161.4, 1180.7, 915.3, 2387.4, 2886.1, 2182.5, 2586.8, 2235.2, 1309.6, 3265.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 508–524 | 517 | 1.8 | 4.0 | 2.7 | 3,432 | 4,160 | – | 82.6 | 52.6 | 3.2 | 4,459 | 49,074 |
| Runwick PostgreSQL (fast worker) | 5 | 503–528 | 512 | 1.8 | 4.2 | 2.7 | 3,432 | 4,160 | – | 81.9 | 52.4 | 3.2 | 4,459 | 49,066 |
| Runwick SQLite | 5 | 622–780 | 773 | 1.1 | 2.7 | 1.3 | – | – | – | 99.6 | – | 1.5 | – | 107,917 |
| Runwick Redis | 5 | 1,113–1,176 | 1,161 | 0.80 | 1.3 | 0.98 | 2,900 | – | 21.0 | 86.5 | 28.8 | 1.2 | 2,969 | 15,839 |
| Runwick Redis (tuned worker) | 5 | 1,153–1,204 | 1,181 | 0.79 | 1.3 | 0.98 | 2,900 | – | 21.0 | 85.7 | 29.2 | 1.2 | 2,969 | 15,831 |
| Wolverine (.NET, PG) | 5 | 810–930 | 915 | 1.1 | 1.6 | 2.0 | 3,306 | 3,302 | – | 121 | 40.8 | 2.5 | 3,455 | 61,059 |
| Wolverine (.NET, SQLite) | 5 | 2,327–2,476 | 2,387 | 0.30 | 2.9 | 0.60 | – | – | – | 126 | – | 0.99 | – | 34,464 |
| Wolverine (.NET, Redis) | 5 | 2,851–2,909 | 2,886 | 0.32 | 0.55 | 0.41 | 1,965 | – | 1.0 | 48.7 | 5.2 | 0.82 | 1,978 | 11,731 |
| BullMQ .NET (PG) | 5 | 1,946–2,224 | 2,182 | 0.39 | 0.70 | 0.52 | 1,781 | 2,014 | – | 68.1 | 46.1 | 0.73 | 1,931 | 42,455 |
| BullMQ .NET (Redis) | 5 | 2,424–2,616 | 2,587 | 0.36 | 0.57 | 0.45 | 1,597 | – | 9.0 | 93.9 | 25.0 | 0.57 | 1,606 | 11,452 |
| River (Go, PG) | 5 | 1,852–2,278 | 2,235 | 0.45 | 0.62 | 0.40 | 3,297 | 1,830 | – | 39.3 | 54.5 | 0.46 | 3,319 | 24,990 |
| pg-boss (Node, PG) | 5 | 1,284–1,352 | 1,310 | 0.77 | 1.1 | 0.72 | 4,608 | 1,689 | – | 27.8 | 71.7 | 0.87 | 4,649 | 25,039 |
| BullMQ (Node, Redis) | 5 | 3,211–3,290 | 3,265 | 0.29 | 0.57 | 0.21 | 1,567 | – | 9.0 | 51.9 | 30.0 | 0.31 | 1,579 | 11,440 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 21586
  bar [1472.5, 1473.7, 2111.4, 4285, 4406.2, 3993.4, 2143.5, 19623.7, 5022.8, 10307.1, 8365.7, 4511.0, 15543.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,464–1,496 | 1,472 | 9.8 | 25.9 | 2.4 | 3,426 | 4,283 | – | 128 | 199 | 2.5 | 3,632 | 26,844 |
| Runwick PostgreSQL (fast worker) | 5 | 1,454–1,506 | 1,474 | 9.7 | 26.2 | 2.4 | 3,427 | 4,283 | – | 128 | 199 | 2.5 | 3,633 | 26,783 |
| Runwick SQLite | 5 | 1,745–2,228 | 2,111 | 7.2 | 12.1 | 0.79 | – | – | – | 163 | – | 0.83 | – | 52,441 |
| Runwick Redis | 5 | 4,166–4,475 | 4,285 | 3.5 | 6.1 | 0.56 | 2,553 | – | 21.0 | 151 | 72.4 | 0.61 | 2,557 | 8,493 |
| Runwick Redis (tuned worker) | 5 | 4,342–4,465 | 4,406 | 3.4 | 5.8 | 0.56 | 2,552 | – | 21.0 | 152 | 73.5 | 0.61 | 2,557 | 8,494 |
| Wolverine (.NET, PG) | 5 | 3,833–4,160 | 3,993 | 3.7 | 8.0 | 0.72 | 2,551 | 3,275 | – | 136 | 107 | 0.83 | 2,581 | 21,379 |
| Wolverine (.NET, SQLite) | 5 | 1,880–2,181 | 2,144 | 4.8 | 45.4 | 0.35 | – | – | – | 78.1 | – | 0.43 | – | 45,185 |
| Wolverine (.NET, Redis) | 5 | 19,526–20,526 | 19,624 | 0.71 | 2.9 | 0.13 | 1,824 | – | 1.00 | 96.1 | 12.8 | 0.21 | 1,830 | 5,066 |
| BullMQ .NET (PG) | 5 | 4,894–5,116 | 5,023 | 3.0 | 5.4 | 0.58 | 1,784 | 2,074 | – | 117 | 150 | 0.63 | 1,815 | 21,574 |
| BullMQ .NET (Redis) | 5 | 10,052–10,528 | 10,307 | 1.5 | 3.0 | 0.17 | 1,473 | – | 9.0 | 127 | 45.3 | 0.20 | 1,474 | 4,470 |
| River (Go, PG) | 5 | 7,837–8,641 | 8,366 | 1.8 | 3.8 | 0.35 | 3,311 | 1,838 | – | 86.1 | 199 | 0.36 | 3,315 | 18,542 |
| pg-boss (Node, PG) | 5 | 4,428–4,535 | 4,511 | 3.4 | 7.4 | 0.76 | 4,616 | 1,790 | – | 47.3 | 274 | 0.79 | 4,625 | 16,690 |
| BullMQ (Node, Redis) | 5 | 15,287–15,906 | 15,543 | 0.94 | 2.2 | 0.09 | 1,505 | – | 9.0 | 79.3 | 62.7 | 0.11 | 1,507 | 4,328 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 31583
  bar [1273.3, 1258.1, 2127.6, 4346.6, 4483, 5993.8, 2281.9, 28711.5, 4378.4, 17710.9, 8764.0, 4492.7, 20435.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,173–1,339 | 1,273 | 41.0 | 177 | 2.9 | 3,475 | 4,776 | – | 115 | 226 | 3.0 | 3,683 | 17,113 |
| Runwick PostgreSQL (fast worker) | 5 | 1,191–1,316 | 1,258 | 41.0 | 189 | 2.9 | 3,476 | 4,791 | – | 117 | 227 | 3.0 | 3,684 | 17,152 |
| Runwick SQLite | 5 | 1,965–2,143 | 2,128 | 29.8 | 45.7 | 0.80 | – | – | – | 164 | – | 0.83 | – | 50,094 |
| Runwick Redis | 5 | 4,214–4,492 | 4,347 | 13.8 | 21.2 | 0.58 | 2,529 | – | 21.0 | 149 | 79.3 | 0.64 | 2,533 | 10,247 |
| Runwick Redis (tuned worker) | 5 | 4,308–4,563 | 4,483 | 13.3 | 19.7 | 0.58 | 2,529 | – | 21.0 | 150 | 80.3 | 0.63 | 2,534 | 10,265 |
| Wolverine (.NET, PG) | 5 | 5,022–6,212 | 5,994 | 9.4 | 20.6 | 0.52 | 2,326 | 3,268 | – | 125 | 122 | 0.63 | 2,358 | 11,451 |
| Wolverine (.NET, SQLite) | 5 | 2,207–2,375 | 2,282 | 27.4 | 75.1 | 0.42 | – | – | – | 96.0 | – | 0.49 | – | 48,808 |
| Wolverine (.NET, Redis) | 5 | 27,503–29,000 | 28,712 | 1.9 | 6.3 | 0.10 | 1,796 | – | 1.00 | 40.0 | 5.9 | 0.16 | 1,806 | 4,271 |
| BullMQ .NET (PG) | 5 | 3,997–4,623 | 4,378 | 12.8 | 25.1 | 0.69 | 1,793 | 2,075 | – | 119 | 157 | 0.73 | 1,825 | 24,941 |
| BullMQ .NET (Redis) | 5 | 17,268–17,917 | 17,711 | 3.2 | 6.7 | 0.13 | 1,458 | – | 9.0 | 144 | 61.8 | 0.15 | 1,460 | 3,572 |
| River (Go, PG) | 5 | 8,695–8,812 | 8,764 | 7.0 | 11.5 | 0.35 | 3,312 | 1,839 | – | 89.5 | 208 | 0.36 | 3,317 | 10,671 |
| pg-boss (Node, PG) | 5 | 4,433–4,724 | 4,493 | 11.8 | 45.6 | 0.80 | 4,626 | 1,925 | – | 49.4 | 292 | 0.83 | 4,636 | 7,260 |
| BullMQ (Node, Redis) | 5 | 19,314–21,065 | 20,436 | 2.9 | 7.2 | 0.09 | 1,492 | – | 9.0 | 93.6 | 71.1 | 0.10 | 1,494 | 3,514 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 58041
  bar [4323.6, 7302.4, 7109.9, 23420.7, 14878.4, 52764.3, 44970.6, 18202.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 4,039–4,430 | 4,324 | 0.29 | – | – | – | 122 | – | 0.31 | – | 15,413 |
| Runwick Redis | 5 | 7,058–7,520 | 7,302 | 0.18 | 1,888 | – | 3.2 | 75.4 | 52.7 | 0.21 | 1,890 | 6,964 |
| Runwick Redis (tuned worker) | 5 | 6,923–7,659 | 7,110 | 0.18 | 1,888 | – | 3.2 | 75.7 | 51.4 | 0.21 | 1,890 | 6,974 |
| BullMQ .NET (PG) | 5 | 22,753–24,112 | 23,421 | 0.05 | 1,378 | 2,006 | – | 60.1 | 55.2 | 0.07 | 1,393 | 4,560 |
| BullMQ .NET (Redis) | 5 | 14,620–15,170 | 14,878 | 0.16 | 1,535 | – | 9.0 | 165 | 62.1 | 0.17 | 1,535 | 3,543 |
| River (Go, PG) | 5 | 48,771–54,424 | 52,764 | 0.02 | 2,315 | 1,793 | – | 51.4 | 74.5 | 0.03 | 2,317 | 5,785 |
| pg-boss (Node, PG) | 5 | 43,710–46,876 | 44,971 | 0.02 | 1,005 | 1,600 | – | 34.5 | 79.3 | 0.04 | 1,061 | 5,548 |
| BullMQ (Node, Redis) | 5 | 18,162–18,497 | 18,203 | 0.07 | 1,430 | – | 9.0 | 60.4 | 60.8 | 0.07 | 1,430 | 3,437 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 47080
  bar [6588.1, 6418.1, 4283.1, 7411.6, 7272.8, 15648.4, 13689.6, 42799.7, 35203.5, 17660.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,308–6,728 | 6,588 | 0.19 | 1,650 | 3,411 | – | 77.1 | 44.7 | 0.23 | 1,753 | 11,112 |
| Runwick PostgreSQL (fast worker) | 5 | 6,385–6,713 | 6,418 | 0.19 | 1,649 | 3,411 | – | 76.4 | 43.1 | 0.24 | 1,752 | 11,108 |
| Runwick SQLite | 5 | 4,129–4,429 | 4,283 | 0.29 | – | – | – | 123 | – | 0.31 | – | 15,045 |
| Runwick Redis | 5 | 7,153–7,907 | 7,412 | 0.18 | 1,888 | – | 3.2 | 75.8 | 53.0 | 0.21 | 1,890 | 6,924 |
| Runwick Redis (tuned worker) | 5 | 7,028–7,796 | 7,273 | 0.18 | 1,888 | – | 3.2 | 76.9 | 52.8 | 0.22 | 1,890 | 6,923 |
| BullMQ .NET (PG) | 5 | 15,382–16,093 | 15,648 | 0.07 | 1,384 | 2,316 | – | 49.0 | 63.0 | 0.09 | 1,399 | 7,007 |
| BullMQ .NET (Redis) | 5 | 13,560–13,974 | 13,690 | 0.15 | 1,575 | – | 9.0 | 141 | 62.2 | 0.17 | 1,576 | 4,132 |
| River (Go, PG) | 5 | 41,867–44,050 | 42,800 | 0.03 | 2,316 | 1,784 | – | 68.2 | 67.5 | 0.04 | 2,323 | 4,255 |
| pg-boss (Node, PG) | 5 | 35,009–37,747 | 35,204 | 0.03 | 1,080 | 1,590 | – | 30.4 | 74.5 | 0.04 | 1,088 | 3,895 |
| BullMQ (Node, Redis) | 5 | 17,045–17,723 | 17,661 | 0.07 | 1,430 | – | 9.0 | 57.3 | 66.9 | 0.08 | 1,431 | 3,891 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 9879
  bar [1987.9, 3224.2, 1676.9, 2723.7, 4172.8, 77.5, 1405.5, 7939.7, 1172.4, 7773.0, 8474.8, 6029.4, 8980.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,810–1,991 | 1,988 | 1,989 | 1,988 | 100 | 1.1 | 3,726 | 7,658 | – | 105 | 119 | 694 | 1.4 | 5,481 | 42,090 |
| Runwick PostgreSQL (fast worker) | 5 | 3,156–3,306 | 3,224 | 3,226 | 3,224 | 100 | 1.0 | 3,639 | 7,840 | – | 129 | 174 | 725 | 1.3 | 5,394 | 41,155 |
| Runwick SQLite | 5 | 1,626–2,145 | 1,677 | 1,677 | 1,677 | 100 | 0.86 | – | – | – | 146 | – | – | 1.2 | – | 55,785 |
| Runwick Redis | 5 | 2,656–2,743 | 2,724 | 2,723 | 2,724 | 100 | 0.70 | 3,910 | – | 13.4 | 97.8 | 71.1 | 165 | 0.93 | 6,002 | 18,785 |
| Runwick Redis (tuned worker) | 5 | 4,036–4,185 | 4,173 | 4,175 | 4,173 | 100 | 0.51 | 3,708 | – | 9.0 | 96.7 | 78.1 | 166 | 0.73 | 5,799 | 16,687 |
| Wolverine (.NET, PG) | 5 | 77.4–77.8 | 77.5 | 77.9 | 77.5 | 100 | 1.1 | 1,855 | 3,661 | – | 7.2 | 6.7 | 445 | 1.8 | 4,421 | 44,117 |
| Wolverine (.NET, SQLite) | 5 | 1,392–1,407 | 1,406 | 1,542 | 1,406 | 100 | 0.60 | – | – | – | 76.2 | – | – | 0.92 | – | 60,582 |
| Wolverine (.NET, Redis) | 5 | 6,605–8,114 | 7,940 | 12,308 | 7,940 | 100 | 0.29 | 1,882 | – | 1.1 | 86.5 | 10.5 | 83.1 | 0.49 | 3,712 | 8,262 |
| BullMQ .NET (PG) | 5 | 1,043–1,407 | 1,172 | – | 1,172 | 99.9 | 2.4 | 3,417 | 4,069 | – | 36.0 | 236 | 503 | 2.5 | 4,812 | 30,936 |
| BullMQ .NET (Redis) | 5 | 6,845–7,974 | 7,773 | – | 7,773 | 100 | 0.28 | 2,033 | – | 27.9 | 144 | 72.4 | 79.3 | 0.45 | 3,581 | 7,448 |
| River (Go, PG) | 5 | 7,831–8,497 | 8,475 | – | 8,475 | 100 | 0.12 | 2,634 | 3,987 | – | 45.7 | 57.4 | 351 | 0.14 | 3,775 | 19,770 |
| pg-boss (Node, PG) | 5 | 5,877–6,208 | 6,029 | – | 6,029 | 100 | 0.17 | 1,762 | 3,028 | – | 30.0 | 76.1 | 339 | 0.21 | 2,821 | 16,863 |
| BullMQ (Node, Redis) | 5 | 8,865–9,569 | 8,981 | – | 8,981 | 100 | 0.15 | 2,063 | – | 27.9 | 57.9 | 77.0 | 88.9 | 0.23 | 3,497 | 7,256 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 12222
  bar [3125.0, 3770.0, 2560.8, 3965.9, 4857.9, 77.6, 1391.6, 9746.6, 894.7, 9099.2, 33.3, 9448.5, 11111.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,992–3,167 | 3,125 | 3,126 | 3,125 | 100 | 0.84 | 3,595 | 8,006 | – | 116 | 140 | 729 | 1.2 | 5,351 | 26,026 |
| Runwick PostgreSQL (fast worker) | 5 | 3,675–3,928 | 3,770 | 3,770 | 3,770 | 100 | 0.93 | 3,593 | 8,155 | – | 132 | 184 | 732 | 1.2 | 5,349 | 26,138 |
| Runwick SQLite | 5 | 1,868–2,780 | 2,561 | 2,560 | 2,561 | 100 | 0.66 | – | – | – | 160 | – | – | 0.99 | – | 43,964 |
| Runwick Redis | 5 | 3,899–4,027 | 3,966 | 3,966 | 3,966 | 100 | 0.49 | 3,662 | – | 9.1 | 90.4 | 73.7 | 170 | 0.71 | 5,754 | 15,624 |
| Runwick Redis (tuned worker) | 5 | 4,764–5,001 | 4,858 | 4,863 | 4,858 | 100 | 0.44 | 3,616 | – | 8.0 | 92.6 | 80.0 | 168 | 0.67 | 5,708 | 15,671 |
| Wolverine (.NET, PG) | 5 | 77.2–77.9 | 77.6 | 77.9 | 77.6 | 100 | 1.0 | 1,831 | 3,647 | – | 7.0 | 6.0 | 438 | 1.7 | 4,394 | 33,987 |
| Wolverine (.NET, SQLite) | 5 | 1,224–1,418 | 1,392 | 1,525 | 1,392 | 100 | 0.59 | – | – | – | 74.8 | – | – | 0.91 | – | 59,349 |
| Wolverine (.NET, Redis) | 5 | 9,333–9,950 | 9,747 | 18,832 | 9,747 | 100 | 0.23 | 1,856 | – | 1.1 | 101 | 11.4 | 88.7 | 0.44 | 3,686 | 6,390 |
| BullMQ .NET (PG) | 5 | 720–968 | 895 | – | 895 | 99.5 | 2.8 | 3,524 | 4,138 | – | 30.9 | 209 | 753 | 2.9 | 4,925 | 18,727 |
| BullMQ .NET (Redis) | 5 | 8,160–9,565 | 9,099 | – | 9,099 | 100 | 0.23 | 2,008 | – | 27.9 | 141 | 72.4 | 100 | 0.40 | 3,548 | 6,582 |
| River (Go, PG) | 5 | 33.3–19,764 | 33.3 | – | 33.3 | 100 | 0.22 | 2,643 | 4,126 | – | 0.40 | 0.40 | 394 | 0.23 | 3,785 | 26,079 |
| pg-boss (Node, PG) | 5 | 8,640–9,664 | 9,448 | – | 9,448 | 100 | 0.12 | 1,582 | 3,138 | – | 31.6 | 78.3 | 362 | 0.15 | 2,642 | 10,514 |
| BullMQ (Node, Redis) | 5 | 10,989–11,662 | 11,111 | – | 11,111 | 100 | 0.15 | 2,045 | – | 27.9 | 63.9 | 81.6 | 97.9 | 0.22 | 3,479 | 6,395 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 110
  bar [99.9, 99.8, 99.8, 99.9, 99.8, 71.5, 87.2, 99.1, 100, 100, 99.8, 99.8, 100]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.7–99.9 | 99.9 | 54.2 | 82.3 | 100 | 34.1 | 129 | 33.0 | 598 | 7.0 | 9,307 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 99.8–99.9 | 99.8 | 58.5 | 118 | 100 | 33.8 | 140 | 32.3 | 602 | 6.9 | 9,311 | dispatch → stored finish |
| Runwick SQLite | 5 | 99.8–99.9 | 99.8 | 52.9 | 77.9 | 100 | 40.1 | 92.5 | – | – | 4.1 | – | dispatch → stored finish |
| Runwick Redis | 5 | 99.9–100 | 99.9 | 26.3 | 51.5 | 100 | 22.3 | 114 | 8.5 | 151 | 3.1 | 7,790 | dispatch → stored finish |
| Runwick Redis (tuned worker) | 5 | 99.8–99.9 | 99.8 | 52.2 | 76.2 | 100 | 26.1 | 114 | 8.0 | 142 | 3.5 | 8,085 | dispatch → stored finish |
| Wolverine (.NET, PG) | 5 | 71.2–71.8 | 71.5 | 7,940 | 11,844 | 100 | 14.9 | 260 | 5.3 | 392 | 3.3 | 5,351 | send → handler return |
| Wolverine (.NET, SQLite) | 5 | 87.1–87.3 | 87.2 | 2,571 | 5,006 | 100 | 15.9 | 252 | – | – | 2.2 | – | send → handler return |
| Wolverine (.NET, Redis) | 5 | 99.0–99.1 | 99.1 | 488 | 986 | 100 | 14.5 | 253 | 1.7 | 88.7 | 1.9 | 3,961 | send → handler return |
| BullMQ .NET (PG) | 5 | 100–100 | 100 | 3.0 | 4.0 | 100 | 26.1 | 82.2 | 33.1 | 582 | 6.1 | 13,738 | add → completed event |
| BullMQ .NET (Redis) | 5 | 100–100 | 100 | 2.0 | 3.0 | 100 | 18.7 | 72.9 | 6.6 | 55.6 | 2.6 | 6,032 | add → completed event |
| River (Go, PG) | 5 | 99.8–99.9 | 99.8 | 125 | 245 | 100 | 7.6 | 17.4 | 6.5 | 384 | 1.4 | 6,796 | insert → completion event |
| pg-boss (Node, PG) | 5 | 99.8–99.8 | 99.8 | 253 | 498 | 100 | 4.1 | 87.5 | 7.2 | 345 | 1.1 | 6,255 | created → handler return |
| BullMQ (Node, Redis) | 5 | 100–100 | 100 | 2.0 | 3.0 | 100 | 7.9 | 130 | 6.6 | 55.0 | 1.5 | 6,018 | add → completed event |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 550
  bar [499.4, 498.8, 499.4, 499.5, 499, 400.8, 485.3, 498.9, 499.8, 499.2, 499.1, 499.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 499 | 35.0 | 318 | 100 | 83.0 | 143 | 128 | 789 | 4.4 | 7,941 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 499–499 | 499 | 63.2 | 302 | 100 | 68.8 | 148 | 105 | 801 | 3.6 | 7,417 | dispatch → stored finish |
| Runwick SQLite | 5 | 499–500 | 499 | 34.0 | 96.2 | 100 | 114 | 109 | – | – | 2.3 | – | dispatch → stored finish |
| Runwick Redis | 5 | 500–500 | 500 | 20.6 | 47.2 | 100 | 52.5 | 120 | 32.1 | 162 | 1.7 | 7,131 | dispatch → stored finish |
| Runwick Redis (tuned worker) | 5 | 499–499 | 499 | 52.9 | 78.5 | 100 | 50.0 | 129 | 27.3 | 154 | 1.6 | 6,890 | dispatch → stored finish |
| Wolverine (.NET, SQLite) | 5 | 396–431 | 401 | 2,936 | 5,426 | 100 | 37.1 | 316 | – | – | 1.1 | – | send → handler return |
| Wolverine (.NET, Redis) | 5 | 485–486 | 485 | 496 | 991 | 100 | 27.3 | 263 | 4.4 | 70.9 | 0.77 | 3,887 | send → handler return |
| BullMQ .NET (PG) | 5 | 499–499 | 499 | 4.0 | 7.0 | 100 | 68.2 | 86.6 | 161 | 442 | 4.7 | 10,428 | add → completed event |
| BullMQ .NET (Redis) | 5 | 500–500 | 500 | 1.0 | 2.0 | 100 | 70.3 | 86.4 | 25.0 | 73.7 | 1.9 | 5,840 | add → completed event |
| River (Go, PG) | 5 | 499–499 | 499 | 87.8 | 239 | 100 | 27.7 | 17.5 | 27.6 | 347 | 1.1 | 6,744 | insert → completion event |
| pg-boss (Node, PG) | 5 | 492–499 | 499 | 259 | 504 | 100 | 8.8 | 141 | 30.5 | 347 | 0.79 | 6,167 | created → handler return |
| BullMQ (Node, Redis) | 5 | 500–500 | 500 | 1.0 | 2.0 | 100 | 17.9 | 139 | 20.3 | 74.0 | 0.78 | 5,435 | add → completed event |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 517 → 2,012 (River) | 1,472 → 7,529 (River) | 1,273 → 7,888 (River) | – → 47,488 (River) | 6,588 → 38,520 (River) | 1,988 → 7,627 (River) | 3,125 → 8,504 (pg-boss) |
| Redis | 1,161 → 2,939 (BullMQ) | 4,285 → 17,661 (Wolverine) | 4,347 → 25,840 (Wolverine) | 7,302 → 16,383 (BullMQ) | 7,412 → 15,895 (BullMQ) | 2,724 → 8,083 (BullMQ) | 3,966 → 10,000 (BullMQ) |
| SQLite | 773 → 2,149 (Wolverine) | 2,111 → 1,929 (Wolverine) | 2,128 → 2,054 (Wolverine) | 4,324 → – | 4,283 → – | 1,677 → 1,265 (Wolverine) | 2,561 → 1,252 (Wolverine) |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| PostgreSQL | 497 | 237 | 260 |
| Redis | 340 | 224 | 116 |
| SQLite | 465 | 247 | 219 |

## Incomplete rounds

Reported, never counted in a median: the store did not agree with the harness that every accepted job finished.

| Library | Test | Round | What the store holds | How far it got |
|---|---|---:|---|---|
| Wolverine (.NET, PG) | normal steady-500 | 1 | succeeded 6780 failed 0 unfinished 8213 of 14993 | – |
| Wolverine (.NET, PG) | normal steady-500 | 2 | succeeded 6760 failed 0 unfinished 8209 of 14989 | – |
| Wolverine (.NET, PG) | normal steady-500 | 3 | succeeded 6740 failed 0 unfinished 8252 of 14992 | – |
| Wolverine (.NET, PG) | normal steady-500 | 4 | succeeded 6760 failed 0 unfinished 8229 of 14989 | – |
| Wolverine (.NET, PG) | normal steady-500 | 5 | succeeded 6740 failed 0 unfinished 8249 of 14989 | – |

**Not applicable:** wolverine-pg bulk, wolverine-pg bulk-100, wolverine-redis bulk, wolverine-redis bulk-100, wolverine-sqlite bulk, wolverine-sqlite bulk-100 (no bulk-enqueue API).

**Failed runs** (see that job's artifact logs): runwick-pg/normal/bulk, runwick-pg-fast/normal/bulk

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg-fast, river, pgboss, wolverine-pg, bullmq-dotnet-pg | v0.1.5-168-gc86a5145 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| writefloor-redis, runwick-redis, runwick-redis-tuned, wolverine-redis, bullmq-dotnet-redis, bullmq | v0.1.5-168-gc86a5145 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| writefloor-sqlite, runwick-sqlite, wolverine-sqlite | v0.1.5-168-gc86a5145 | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| bullmq--normal | bullmq 6.7.2 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| bullmq-dotnet-pg--normal | bullmq-dotnet 1.3.7 (postgres) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| bullmq-dotnet-redis--normal | bullmq-dotnet 1.3.7 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| pgboss--normal | pg-boss 12.38.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| river--normal | river v0.50.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| runwick-pg--normal | runwick v0.1.5-168-gc86a5145 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| runwick-pg-fast--normal | runwick v0.1.5-168-gc86a5145 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| runwick-redis--normal | runwick v0.1.5-168-gc86a5145 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| runwick-redis-tuned--normal | runwick v0.1.5-168-gc86a5145 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| runwick-sqlite--normal | runwick v0.1.5-168-gc86a5145 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | c86a5145 |
| wolverine-pg--normal | wolverine 6.65.1 (postgres) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| wolverine-redis--normal | wolverine 6.65.1 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| wolverine-sqlite--normal | wolverine 6.65.1 (sqlite) | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | c86a5145 |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| writefloor-redis--normal | writefloor-redis | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | c86a5145 |
| writefloor-sqlite--normal | writefloor-sqlite | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | c86a5145 |
