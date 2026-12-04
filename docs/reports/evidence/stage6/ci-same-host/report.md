# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg", "writefloor-sqlite", "writefloor-redis"]
  y-axis "jobs/s" 0 --> 4976
  bar [4176.9, 4054.9, 4523.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 3 | 4,151–4,274 | 4,177 | 239 | – | – | 0.41 | 1,197 | – |
| Floor: one INSERT (SQLite FULL) | 3 | 1,783–4,564 | 4,055 | 247 | – | – | 0.10 | – | – |
| Floor: one XADD (Redis AOF always) | 3 | 3,991–4,543 | 4,523 | 221 | – | – | 0.31 | – | 0.99 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg", "writefloor-sqlite", "writefloor-redis"]
  y-axis "jobs/s" 0 --> 42675
  bar [14923.7, 4792.5, 38795.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 3 | 14,269–15,958 | 14,924 | 67.0 | – | – | 0.18 | 1,212 | – |
| Floor: one INSERT (SQLite FULL) | 3 | 3,387–5,445 | 4,792 | 209 | – | – | 0.07 | – | – |
| Floor: one XADD (Redis AOF always) | 3 | 32,504–38,926 | 38,796 | 25.8 | – | – | 0.05 | – | 0.98 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 3400
  bar [343.4, 621.5, 1036.5, 1035.5, 943.4, 1975.5, 2751.4, 2127.3, 2531.9, 2295.2, 1323.1, 3090.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 341–346 | 343 | 2.7 | 4.0 | 4.0 | 3,430 | 4,142 | – | 65.3 | 68.7 | 4.5 | 4,403 | 48,959 |
| Runwick SQLite | 3 | 218–718 | 622 | 0.99 | 8.3 | 1.4 | – | – | – | 88.1 | – | 1.6 | – | 110,129 |
| Runwick Redis | 3 | 988–1,052 | 1,036 | 0.90 | 1.4 | 1.1 | 2,883 | – | 22.0 | 79.4 | 35.5 | 1.4 | 2,952 | 15,913 |
| Runwick Redis (tuned worker) | 3 | 1,027–1,042 | 1,036 | 0.90 | 1.5 | 1.1 | 2,883 | – | 22.0 | 82.0 | 35.7 | 1.4 | 2,952 | 15,909 |
| Wolverine (.NET, PG) | 3 | 940–954 | 943 | 1.0 | 1.6 | 1.9 | 3,305 | 3,301 | – | 124 | 40.7 | 2.5 | 3,455 | 61,059 |
| Wolverine (.NET, SQLite) | 3 | 1,344–2,083 | 1,976 | 0.28 | 2.1 | 0.65 | – | – | – | 118 | – | 0.98 | – | 33,272 |
| Wolverine (.NET, Redis) | 3 | 2,614–2,887 | 2,751 | 0.34 | 0.59 | 0.41 | 1,964 | – | 1.00 | 37.2 | 4.1 | 0.83 | 1,977 | 11,727 |
| BullMQ .NET (PG) | 3 | 2,075–2,303 | 2,127 | 0.41 | 0.67 | 0.52 | 1,781 | 2,014 | – | 67.8 | 45.6 | 0.74 | 1,931 | 42,455 |
| BullMQ .NET (Redis) | 3 | 2,531–2,536 | 2,532 | 0.36 | 0.57 | 0.48 | 1,597 | – | 9.0 | 98.4 | 25.1 | 0.61 | 1,606 | 11,457 |
| River (Go, PG) | 3 | 2,252–2,325 | 2,295 | 0.44 | 0.60 | 0.38 | 3,298 | 1,831 | – | 39.5 | 54.1 | 0.44 | 3,319 | 24,990 |
| pg-boss (Node, PG) | 3 | 1,309–1,344 | 1,323 | 0.76 | 1.1 | 0.71 | 4,606 | 1,688 | – | 28.6 | 70.9 | 0.85 | 4,649 | 25,039 |
| BullMQ (Node, Redis) | 3 | 3,066–3,238 | 3,091 | 0.30 | 0.65 | 0.22 | 1,567 | – | 9.0 | 52.3 | 30.1 | 0.32 | 1,579 | 11,444 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 20872
  bar [827.3, 1156.4, 2996.8, 3014.3, 4203.7, 1947.1, 18974.1, 5273.1, 10276.2, 8706.8, 4617.3, 15591]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 822–868 | 827 | 18.4 | 39.0 | 4.5 | 3,446 | 4,314 | – | 77.1 | 278 | 4.6 | 3,641 | 26,993 |
| Runwick SQLite | 3 | 557–1,489 | 1,156 | 8.9 | 97.1 | 0.84 | – | – | – | 96.5 | – | 0.87 | – | 53,459 |
| Runwick Redis | 3 | 2,911–3,015 | 2,997 | 5.1 | 7.9 | 0.72 | 2,553 | – | 22.0 | 123 | 81.4 | 0.77 | 2,558 | 8,543 |
| Runwick Redis (tuned worker) | 3 | 2,968–3,026 | 3,014 | 5.1 | 7.6 | 0.72 | 2,553 | – | 22.0 | 121 | 82.0 | 0.77 | 2,557 | 8,539 |
| Wolverine (.NET, PG) | 3 | 4,145–4,210 | 4,204 | 3.5 | 7.4 | 0.69 | 2,551 | 3,275 | – | 136 | 106 | 0.80 | 2,581 | 21,393 |
| Wolverine (.NET, SQLite) | 3 | 1,888–2,033 | 1,947 | 3.4 | 86.6 | 0.30 | – | – | – | 63.6 | – | 0.37 | – | 44,313 |
| Wolverine (.NET, Redis) | 3 | 16,969–19,097 | 18,974 | 0.73 | 3.2 | 0.14 | 1,824 | – | 1.00 | 66.8 | 8.6 | 0.22 | 1,829 | 5,063 |
| BullMQ .NET (PG) | 3 | 5,190–5,309 | 5,273 | 2.8 | 5.0 | 0.56 | 1,784 | 2,074 | – | 116 | 152 | 0.61 | 1,815 | 21,578 |
| BullMQ .NET (Redis) | 3 | 10,210–10,470 | 10,276 | 1.5 | 2.9 | 0.18 | 1,475 | – | 9.0 | 130 | 47.3 | 0.20 | 1,476 | 4,471 |
| River (Go, PG) | 3 | 8,592–8,791 | 8,707 | 1.7 | 3.7 | 0.34 | 3,311 | 1,838 | – | 86.1 | 199 | 0.35 | 3,315 | 18,656 |
| pg-boss (Node, PG) | 3 | 4,592–4,645 | 4,617 | 3.3 | 7.4 | 0.75 | 4,616 | 1,791 | – | 47.9 | 277 | 0.78 | 4,625 | 16,799 |
| BullMQ (Node, Redis) | 3 | 15,220–15,593 | 15,591 | 0.93 | 2.2 | 0.10 | 1,505 | – | 9.0 | 81.2 | 61.7 | 0.11 | 1,508 | 4,330 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 28667
  bar [776.9, 1455.8, 2979.9, 3056.2, 6128.1, 1928, 26061.2, 4473.6, 17500.1, 9168.5, 4688.4, 20532.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 772–849 | 777 | 67.7 | 252 | 4.8 | 3,493 | 4,860 | – | 75.0 | 284 | 4.9 | 3,690 | 17,061 |
| Runwick SQLite | 3 | 782–1,558 | 1,456 | 39.7 | 331 | 0.77 | – | – | – | 112 | – | 0.80 | – | 54,995 |
| Runwick Redis | 3 | 2,917–3,074 | 2,980 | 20.4 | 28.3 | 0.72 | 2,529 | – | 22.0 | 118 | 85.1 | 0.77 | 2,533 | 10,242 |
| Runwick Redis (tuned worker) | 3 | 2,982–3,057 | 3,056 | 20.0 | 26.7 | 0.72 | 2,529 | – | 22.0 | 118 | 86.4 | 0.78 | 2,533 | 10,232 |
| Wolverine (.NET, PG) | 3 | 5,890–6,146 | 6,128 | 9.2 | 19.6 | 0.51 | 2,329 | 3,268 | – | 126 | 120 | 0.62 | 2,361 | 11,543 |
| Wolverine (.NET, SQLite) | 3 | 1,901–2,094 | 1,928 | 24.1 | 230 | 0.36 | – | – | – | 75.1 | – | 0.43 | – | 45,443 |
| Wolverine (.NET, Redis) | 3 | 25,788–27,647 | 26,061 | 2.2 | 7.2 | 0.10 | 1,795 | – | 1.00 | 45.6 | 5.7 | 0.18 | 1,807 | 4,257 |
| BullMQ .NET (PG) | 3 | 4,372–4,614 | 4,474 | 12.6 | 24.1 | 0.67 | 1,793 | 2,075 | – | 116 | 160 | 0.72 | 1,825 | 24,933 |
| BullMQ .NET (Redis) | 3 | 16,517–17,605 | 17,500 | 3.2 | 7.0 | 0.14 | 1,457 | – | 9.0 | 146 | 60.9 | 0.16 | 1,459 | 3,566 |
| River (Go, PG) | 3 | 8,976–9,175 | 9,168 | 6.7 | 11.4 | 0.34 | 3,312 | 1,839 | – | 89.7 | 210 | 0.35 | 3,317 | 10,740 |
| pg-boss (Node, PG) | 3 | 4,425–4,708 | 4,688 | 11.5 | 44.6 | 0.77 | 4,627 | 1,925 | – | 49.5 | 292 | 0.80 | 4,637 | 7,317 |
| BullMQ (Node, Redis) | 3 | 19,827–20,535 | 20,533 | 2.9 | 6.9 | 0.09 | 1,492 | – | 9.0 | 95.9 | 71.2 | 0.10 | 1,494 | 3,518 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 59909
  bar [1250.8, 3573.9, 6448.1, 6219.3, 23419.4, 14606.5, 54462.9, 45800.0, 17917.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 1,248–1,267 | 1,251 | 0.90 | 1,651 | 3,415 | – | 22.1 | 90.7 | 0.95 | 1,748 | 11,550 |
| Runwick SQLite | 3 | 2,538–3,583 | 3,574 | 0.30 | – | – | – | 107 | – | 0.32 | – | 15,413 |
| Runwick Redis | 3 | 6,190–6,505 | 6,448 | 0.20 | 1,888 | – | 4.2 | 68.9 | 60.2 | 0.24 | 1,890 | 6,905 |
| Runwick Redis (tuned worker) | 3 | 6,178–6,540 | 6,219 | 0.21 | 1,888 | – | 4.2 | 68.7 | 58.1 | 0.24 | 1,890 | 6,895 |
| BullMQ .NET (PG) | 3 | 23,088–23,702 | 23,419 | 0.05 | 1,378 | 2,006 | – | 62.1 | 54.7 | 0.07 | 1,393 | 4,560 |
| BullMQ .NET (Redis) | 3 | 14,086–14,708 | 14,606 | 0.17 | 1,523 | – | 9.0 | 167 | 63.8 | 0.18 | 1,524 | 3,537 |
| River (Go, PG) | 3 | 51,142–55,643 | 54,463 | 0.02 | 2,317 | 1,793 | – | 51.4 | 76.1 | 0.03 | 2,318 | 5,784 |
| pg-boss (Node, PG) | 3 | 42,436–45,898 | 45,800 | 0.02 | 1,005 | 1,601 | – | 34.4 | 76.9 | 0.04 | 1,061 | 5,548 |
| BullMQ (Node, Redis) | 3 | 17,773–17,984 | 17,918 | 0.07 | 1,430 | – | 9.0 | 61.9 | 60.9 | 0.08 | 1,430 | 3,405 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 48261
  bar [1257.7, 3332.3, 6138.4, 6217.6, 15684.6, 12892.4, 43873.2, 35313.9, 17196]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 1,252–1,271 | 1,258 | 0.90 | 1,650 | 3,412 | – | 22.3 | 90.5 | 0.95 | 1,747 | 7,765 |
| Runwick SQLite | 3 | 3,289–3,498 | 3,332 | 0.30 | – | – | – | 99.8 | – | 0.32 | – | 15,781 |
| Runwick Redis | 3 | 6,049–6,250 | 6,138 | 0.21 | 1,888 | – | 4.2 | 69.5 | 57.5 | 0.25 | 1,890 | 6,875 |
| Runwick Redis (tuned worker) | 3 | 6,075–6,222 | 6,218 | 0.21 | 1,888 | – | 4.2 | 69.5 | 57.1 | 0.24 | 1,890 | 6,914 |
| BullMQ .NET (PG) | 3 | 15,678–15,815 | 15,685 | 0.07 | 1,385 | 2,316 | – | 49.2 | 62.1 | 0.09 | 1,400 | 7,007 |
| BullMQ .NET (Redis) | 3 | 12,879–13,267 | 12,892 | 0.18 | 1,597 | – | 9.0 | 161 | 59.5 | 0.20 | 1,598 | 4,178 |
| River (Go, PG) | 3 | 43,483–44,708 | 43,873 | 0.03 | 2,316 | 1,784 | – | 68.1 | 68.1 | 0.04 | 2,324 | 4,255 |
| pg-boss (Node, PG) | 3 | 35,003–35,794 | 35,314 | 0.03 | 1,080 | 1,590 | – | 30.2 | 74.2 | 0.04 | 1,088 | 3,898 |
| BullMQ (Node, Redis) | 3 | 16,506–17,230 | 17,196 | 0.07 | 1,430 | – | 9.0 | 57.7 | 66.5 | 0.08 | 1,431 | 3,891 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (jobs finished/s)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 9849
  bar [840.7, 1017.5, 2653.6, 4025.1, 77.5, 1526.8, 7522, 990.7, 7191.8, 8655.3, 6208.8, 8953.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 807–1,298 | 841 | 841 | 841 | 100 | 2.1 | 3,757 | 7,880 | – | 39.3 | 182 | 705 | 3.7 | 5,505 | 43,018 |
| Runwick SQLite | 3 | 605–1,627 | 1,018 | 1,018 | 1,017 | 100 | 0.73 | – | – | – | 76.5 | – | – | 1.1 | – | 56,926 |
| Runwick Redis | 3 | 2,613–2,715 | 2,654 | 2,654 | 2,654 | 100 | 0.71 | 3,913 | – | 13.5 | 94.3 | 72.9 | 167 | 0.97 | 6,006 | 18,817 |
| Runwick Redis (tuned worker) | 3 | 3,984–4,034 | 4,025 | 4,025 | 4,022 | 100 | 0.53 | 3,701 | – | 9.0 | 94.7 | 80.4 | 159 | 0.78 | 5,793 | 16,659 |
| Wolverine (.NET, PG) | 3 | 77.4–77.5 | 77.5 | 77.8 | 77.5 | 100 | 1.1 | 1,852 | 3,660 | – | 7.1 | 6.7 | 445 | 1.8 | 4,418 | 43,937 |
| Wolverine (.NET, SQLite) | 3 | 1,381–1,531 | 1,527 | 1,684 | 1,527 | 100 | 0.52 | – | – | – | 68.6 | – | – | 0.81 | – | 59,822 |
| Wolverine (.NET, Redis) | 3 | 6,872–7,819 | 7,522 | 11,862 | 7,522 | 100 | 0.31 | 1,881 | – | 1.1 | 106 | 12.9 | 80.9 | 0.50 | 3,709 | 8,121 |
| BullMQ .NET (PG) | 3 | 913–1,111 | 991 | 991 | 991 | 99.8 | 2.4 | 3,425 | 4,095 | – | 31.1 | 202 | 505 | 2.5 | 4,820 | 30,997 |
| BullMQ .NET (Redis) | 3 | 6,935–7,240 | 7,192 | 7,192 | 7,192 | 100 | 0.29 | 2,030 | – | 27.9 | 133 | 70.6 | 81.1 | 0.45 | 3,554 | 7,414 |
| River (Go, PG) | 3 | 8,480–8,663 | 8,655 | 8,655 | 8,655 | 100 | 0.12 | 2,634 | 3,992 | – | 45.7 | 57.7 | 355 | 0.14 | 3,775 | 19,769 |
| pg-boss (Node, PG) | 3 | 6,036–6,221 | 6,209 | 6,209 | 6,209 | 100 | 0.17 | 1,762 | 3,030 | – | 29.5 | 76.2 | 339 | 0.21 | 2,823 | 16,864 |
| BullMQ (Node, Redis) | 3 | 8,772–9,164 | 8,954 | 8,953 | 8,953 | 100 | 0.16 | 2,064 | – | 27.9 | 60.2 | 78.2 | 87.8 | 0.24 | 3,497 | 7,220 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 12257
  bar [2163, 1480.3, 3964.2, 4809, 77.5, 1365.8, 9633.4, 789.3, 8887.8, 33.2, 9675.1, 11142.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 2,126–2,261 | 2,163 | 2,163 | 2,163 | 100 | 1.3 | 3,595 | 8,093 | – | 62.4 | 240 | 720 | 2.5 | 5,344 | 26,483 |
| Runwick SQLite | 3 | 938–2,164 | 1,480 | 1,480 | 1,480 | 100 | 0.60 | – | – | – | 88.1 | – | – | 0.94 | – | 43,710 |
| Runwick Redis | 3 | 3,862–3,974 | 3,964 | 3,964 | 3,962 | 100 | 0.50 | 3,663 | – | 9.1 | 87.5 | 75.6 | 166 | 0.75 | 5,754 | 15,628 |
| Runwick Redis (tuned worker) | 3 | 4,738–4,935 | 4,809 | 4,809 | 4,806 | 100 | 0.45 | 3,616 | – | 8.0 | 90.0 | 81.2 | 164 | 0.70 | 5,707 | 15,512 |
| Wolverine (.NET, PG) | 3 | 77.5–77.6 | 77.5 | 77.9 | 77.5 | 100 | 1.0 | 1,849 | 3,641 | – | 6.9 | 5.9 | 462 | 1.7 | 4,414 | 34,356 |
| Wolverine (.NET, SQLite) | 3 | 1,234–1,964 | 1,366 | 1,519 | 1,366 | 100 | 0.51 | – | – | – | 64.3 | – | – | 0.81 | – | 59,808 |
| Wolverine (.NET, Redis) | 3 | 9,198–9,657 | 9,633 | 19,418 | 9,634 | 100 | 0.23 | 1,857 | – | 1.1 | 98.8 | 10.9 | 87.5 | 0.45 | 3,685 | 6,353 |
| BullMQ .NET (PG) | 3 | 773–964 | 789 | 789 | 789 | 99.3 | 2.9 | 3,536 | 4,124 | – | 26.4 | 205 | 750 | 3.0 | 4,938 | 18,707 |
| BullMQ .NET (Redis) | 3 | 7,849–9,592 | 8,888 | 8,889 | 8,889 | 100 | 0.24 | 2,008 | – | 27.9 | 140 | 73.3 | 101 | 0.40 | 3,585 | 6,599 |
| River (Go, PG) | 3 | 33.1–18,999 | 33.2 | 33.3 | 33.3 | 100 | 0.21 | 2,644 | 4,125 | – | 0.40 | 0.40 | 397 | 0.23 | 3,785 | 26,062 |
| pg-boss (Node, PG) | 3 | 9,494–9,723 | 9,675 | 9,675 | 9,675 | 100 | 0.11 | 1,581 | 3,137 | – | 31.8 | 78.5 | 363 | 0.15 | 2,640 | 10,513 |
| BullMQ (Node, Redis) | 3 | 11,020–11,290 | 11,143 | 11,142 | 11,142 | 100 | 0.15 | 2,046 | – | 27.9 | 64.5 | 81.4 | 97.9 | 0.23 | 3,480 | 6,407 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 110
  bar [99.8, 99.8, 99.9, 99.9, 71.3, 87, 99.1, 100, 100, 99.8, 99.8, 100]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 99.8–99.9 | 99.8 | 58.0 | 85.6 | 100 | 36.0 | 136 | 54.3 | 599 | 9.4 | 9,327 |
| Runwick SQLite | 3 | 99.8–99.8 | 99.8 | 63.8 | 338 | 100 | 38.0 | 90.1 | – | – | 3.9 | – |
| Runwick Redis | 3 | 99.9–99.9 | 99.9 | 26.7 | 51.6 | 100 | 23.1 | 88.6 | 10.0 | 151 | 3.4 | 7,799 |
| Runwick Redis (tuned worker) | 3 | 99.8–99.9 | 99.9 | 51.8 | 76.4 | 100 | 27.0 | 89.6 | 9.5 | 144 | 3.7 | 8,125 |
| Wolverine (.NET, PG) | 3 | 71.3–71.7 | 71.3 | 7,962 | 11,871 | 100 | 14.8 | 260 | 5.2 | 392 | 3.2 | 5,347 |
| Wolverine (.NET, SQLite) | 3 | 85.8–87.1 | 87.0 | 2,566 | 5,002 | 100 | 14.9 | 254 | – | – | 2.1 | – |
| Wolverine (.NET, Redis) | 3 | 99.1–99.2 | 99.1 | 492 | 986 | 100 | 15.1 | 224 | 1.8 | 87.5 | 1.9 | 3,960 |
| BullMQ .NET (PG) | 3 | 100–100 | 100 | 3.0 | 4.0 | 100 | 25.7 | 82.4 | 33.4 | 494 | 6.1 | 13,732 |
| BullMQ .NET (Redis) | 3 | 100–100 | 100 | 2.0 | 3.0 | 100 | 19.5 | 50.6 | 7.0 | 56.1 | 2.7 | 6,033 |
| River (Go, PG) | 3 | 99.8–99.8 | 99.8 | 125 | 246 | 100 | 7.4 | 17.3 | 6.5 | 382 | 1.4 | 6,797 |
| pg-boss (Node, PG) | 3 | 99.8–100.0 | 99.8 | 253 | 501 | 100 | 3.9 | 87.6 | 7.1 | 345 | 1.1 | 6,257 |
| BullMQ (Node, Redis) | 3 | 100–100 | 100 | 2.0 | 3.0 | 100 | 8.3 | 132 | 6.9 | 55.6 | 1.6 | 6,018 |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "runwick-redis-tuned", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq"]
  y-axis "jobs/s" 0 --> 550
  bar [499.2, 444.7, 499.5, 498.9, 405.3, 485.7, 498.9, 499.8, 499.3, 499.1, 499.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 441–499 | 499 | 51.7 | 682 | 100 | 73.2 | 148 | 248 | 778 | 6.6 | 7,532 |
| Runwick SQLite | 3 | 288–461 | 445 | 88.5 | 742 | 100 | 91.3 | 96.9 | – | – | 2.1 | – |
| Runwick Redis | 3 | 499–500 | 500 | 19.6 | 47.1 | 100 | 54.1 | 116 | 37.8 | 160 | 1.9 | 7,167 |
| Runwick Redis (tuned worker) | 3 | 499–499 | 499 | 53.0 | 78.9 | 100 | 51.0 | 106 | 34.2 | 157 | 1.8 | 6,885 |
| Wolverine (.NET, SQLite) | 3 | 403–434 | 405 | 3,019 | 5,410 | 100 | 36.4 | 308 | – | – | 1.1 | – |
| Wolverine (.NET, Redis) | 3 | 486–486 | 486 | 498 | 991 | 100 | 27.9 | 234 | 4.5 | 70.7 | 0.79 | 3,886 |
| BullMQ .NET (PG) | 3 | 166–499 | 499 | 4.0 | 8.0 | 100 | 66.8 | 86.1 | 164 | 443 | 4.8 | 10,349 |
| BullMQ .NET (Redis) | 3 | 500–500 | 500 | 1.0 | 2.0 | 100 | 71.7 | 66.7 | 26.0 | 73.2 | 2.0 | 5,829 |
| River (Go, PG) | 3 | 499–499 | 499 | 91.9 | 244 | 100 | 26.8 | 17.6 | 26.6 | 348 | 1.1 | 6,740 |
| pg-boss (Node, PG) | 3 | 499–499 | 499 | 259 | 504 | 100 | 8.6 | 141 | 30.3 | 344 | 0.79 | 6,167 |
| BullMQ (Node, Redis) | 3 | 500–500 | 500 | 1.0 | 2.0 | 100 | 18.5 | 134 | 20.8 | 73.8 | 0.80 | 5,437 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 343 → 2,066 (River) | 827 → 7,836 (River) | 777 → 8,252 (River) | 1,251 → 49,017 (River) | 1,258 → 39,486 (River) | 841 → 7,790 (River) | 2,163 → 8,708 (pg-boss) |
| Redis | 1,036 → 2,782 (BullMQ) | 2,997 → 17,077 (Wolverine) | 2,980 → 23,455 (Wolverine) | 6,448 → 16,126 (BullMQ) | 6,138 → 15,476 (BullMQ) | 2,654 → 8,059 (BullMQ) | 3,964 → 10,029 (BullMQ) |
| SQLite | 622 → 1,778 (Wolverine) | 1,156 → 1,752 (Wolverine) | 1,456 → 1,735 (Wolverine) | 3,574 → – | 3,332 → – | 1,018 → 1,374 (Wolverine) | 1,480 → 1,229 (Wolverine) |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| PostgreSQL | 484 | 239 | 245 |
| Redis | 360 | 221 | 138 |
| SQLite | 562 | 247 | 316 |

## Incomplete rounds

Reported, never counted in a median: the store did not agree with the harness that every accepted job finished.

| Library | Test | Round | What the store holds | How far it got |
|---|---|---:|---|---|
| Wolverine (.NET, PG) | normal steady-500 | 1 | succeeded 6740 failed 0 unfinished 8253 of 14993 | – |
| Wolverine (.NET, PG) | normal steady-500 | 2 | succeeded 6740 failed 0 unfinished 8252 of 14992 | – |
| Wolverine (.NET, PG) | normal steady-500 | 3 | succeeded 6740 failed 0 unfinished 8248 of 14988 | – |

**Not applicable:** wolverine-pg bulk, wolverine-pg bulk-100, wolverine-redis bulk, wolverine-redis bulk-100, wolverine-sqlite bulk, wolverine-sqlite bulk-100 (no bulk-enqueue API).

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, river, pgboss, wolverine-pg, bullmq-dotnet-pg | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| writefloor-redis, runwick-redis, runwick-redis-tuned, wolverine-redis, bullmq-dotnet-redis, bullmq | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| writefloor-sqlite, runwick-sqlite, wolverine-sqlite | v0.1.5-144-g984ef379 | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| bullmq--normal | bullmq 6.7.2 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| bullmq-dotnet-pg--normal | bullmq-dotnet 1.3.7 (postgres) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| bullmq-dotnet-redis--normal | bullmq-dotnet 1.3.7 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| pgboss--normal | pg-boss 12.38.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| river--normal | river v0.50.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| runwick-pg--normal | runwick v0.1.5-144-g984ef379 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| runwick-redis--normal | runwick v0.1.5-144-g984ef379 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| runwick-redis-tuned--normal | runwick v0.1.5-144-g984ef379 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| runwick-sqlite--normal | runwick v0.1.5-144-g984ef379 | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 984ef379 |
| wolverine-pg--normal | wolverine 6.65.1 (postgres) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| wolverine-redis--normal | wolverine 6.65.1 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| wolverine-sqlite--normal | wolverine 6.65.1 (sqlite) | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 984ef379 |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| writefloor-redis--normal | writefloor-redis | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| writefloor-sqlite--normal | writefloor-sqlite | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 984ef379 |
