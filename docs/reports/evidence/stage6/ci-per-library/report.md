# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 3556
  bar [339.4, 1006.5, 713.5, 928.5, 2048.9, 2672.3, 1345.3, 2332, 2304.5, 1356.6, 3232.7, 2291.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 285–341 | 339 | 2.8 | 4.5 | 4.1 | 3,430 | 4,142 | – | 65.9 | 68.6 | 4.6 | 4,402 | 49,025 |
| Runwick SQLite | 3 | 552–1,016 | 1,006 | 0.90 | 1.9 | 1.1 | – | – | – | 112 | – | 1.3 | – | 113,392 |
| Runwick Redis | 3 | 649–738 | 714 | 1.2 | 3.8 | 1.7 | 2,709 | – | 22.0 | 87.3 | 35.4 | 2.2 | 2,727 | 7,918 |
| Wolverine (.NET, PG) | 3 | 923–947 | 928 | 1.0 | 1.8 | 2.0 | 3,305 | 3,302 | – | 123 | 40.2 | 2.5 | 3,453 | 44,384 |
| Wolverine (.NET, SQLite) | 3 | 2,014–2,049 | 2,049 | 0.43 | 2.7 | 0.88 | – | – | – | 141 | – | 1.3 | – | 30,867 |
| Wolverine (.NET, Redis) | 3 | 2,534–2,811 | 2,672 | 0.35 | 0.59 | 0.40 | 1,965 | – | 1.0 | 47.0 | 4.8 | 0.81 | 1,977 | 11,735 |
| BullMQ .NET (PG) | 3 | 1,256–1,345 | 1,345 | 0.67 | 1.0 | 0.76 | 1,781 | 2,014 | – | 61.0 | 43.2 | 1.1 | 1,931 | 12,886 |
| BullMQ .NET (Redis) | 3 | 1,833–2,348 | 2,332 | 0.40 | 0.58 | 0.43 | 1,597 | – | 9.0 | 85.9 | 20.8 | 0.56 | 1,606 | 5,736 |
| River (Go, PG) | 3 | 2,194–2,331 | 2,304 | 0.44 | 0.60 | 0.39 | 3,298 | 1,832 | – | 39.6 | 54.3 | 0.43 | 3,319 | 25,182 |
| pg-boss (Node, PG) | 3 | 1,345–1,375 | 1,357 | 0.74 | 1.1 | 0.69 | 4,607 | 1,691 | – | 27.8 | 71.2 | 0.84 | 4,649 | 25,190 |
| BullMQ (Node, Redis) | 3 | 2,699–3,274 | 3,233 | 0.29 | 0.59 | 0.21 | 1,570 | – | 9.0 | 51.1 | 30.8 | 0.30 | 1,579 | 11,436 |
| Laravel for Rust (Redis) | 3 | 2,288–2,439 | 2,291 | 0.42 | 0.66 | – | – | – | – | 13.7 | 16.1 | 0.14 | 1,671 | 5,521 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 20854
  bar [814, 2049.4, 2041.3, 4274.1, 1960.3, 18958.2, 2958.6, 11077.1, 9108.4, 4592.7, 15943.3, 10976.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 812–816 | 814 | 18.5 | 39.7 | 4.6 | 3,451 | 4,316 | – | 76.7 | 276 | 4.7 | 3,646 | 20,303 |
| Runwick SQLite | 3 | 1,866–2,086 | 2,049 | 7.7 | 12.2 | 0.76 | – | – | – | 153 | – | 0.79 | – | 55,154 |
| Runwick Redis | 3 | 1,847–2,113 | 2,041 | 7.2 | 13.9 | 1.1 | 2,553 | – | 22.0 | 124 | 82.6 | 1.2 | 2,558 | 5,165 |
| Wolverine (.NET, PG) | 3 | 3,612–4,276 | 4,274 | 3.5 | 7.1 | 0.68 | 2,552 | 3,275 | – | 136 | 108 | 0.78 | 2,581 | 18,058 |
| Wolverine (.NET, SQLite) | 3 | 1,919–2,065 | 1,960 | 6.1 | 40.7 | 0.43 | – | – | – | 90.0 | – | 0.52 | – | 45,987 |
| Wolverine (.NET, Redis) | 3 | 17,931–19,269 | 18,958 | 0.76 | 2.8 | 0.14 | 1,824 | – | 1.00 | 98.1 | 12.3 | 0.21 | 1,829 | 5,172 |
| BullMQ .NET (PG) | 3 | 1,631–2,993 | 2,959 | 5.0 | 8.0 | 0.91 | 1,784 | 2,074 | – | 120 | 129 | 0.97 | 1,815 | 10,794 |
| BullMQ .NET (Redis) | 3 | 8,729–12,118 | 11,077 | 1.3 | 2.9 | 0.16 | 1,476 | – | 9.0 | 127 | 40.8 | 0.18 | 1,477 | 2,238 |
| River (Go, PG) | 3 | 8,551–9,146 | 9,108 | 1.6 | 3.4 | 0.33 | 3,310 | 1,838 | – | 85.8 | 202 | 0.34 | 3,315 | 12,000 |
| pg-boss (Node, PG) | 3 | 4,582–4,626 | 4,593 | 3.3 | 7.4 | 0.73 | 4,616 | 1,791 | – | 47.1 | 272 | 0.76 | 4,625 | 9,950 |
| BullMQ (Node, Redis) | 3 | 14,509–15,988 | 15,943 | 0.93 | 2.1 | 0.09 | 1,506 | – | 9.0 | 79.6 | 62.6 | 0.11 | 1,508 | 4,309 |
| Laravel for Rust (Redis) | 3 | 9,302–11,696 | 10,977 | 1.4 | 1.9 | – | – | – | – | 34.7 | 31.2 | 0.06 | 1,505 | 2,200 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 28755
  bar [808.4, 2031.4, 2204.3, 6169.3, 2009, 26140.8, 2633.4, 19447.2, 9163.8, 4614.2, 19828.1, 21186.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 781–827 | 808 | 65.5 | 262 | 4.6 | 3,493 | 4,883 | – | 77.8 | 278 | 4.7 | 3,690 | 17,082 |
| Runwick SQLite | 3 | 1,988–2,065 | 2,031 | 32.1 | 47.4 | 0.75 | – | – | – | 152 | – | 0.78 | – | 54,610 |
| Runwick Redis | 3 | 1,878–2,205 | 2,204 | 27.5 | 39.6 | 1.0 | 2,529 | – | 22.0 | 126 | 79.1 | 1.1 | 2,534 | 4,221 |
| Wolverine (.NET, PG) | 3 | 6,159–6,308 | 6,169 | 9.2 | 18.7 | 0.50 | 2,327 | 3,268 | – | 126 | 121 | 0.61 | 2,359 | 11,511 |
| Wolverine (.NET, SQLite) | 3 | 1,866–2,083 | 2,009 | 28.6 | 165 | 0.48 | – | – | – | 98.9 | – | 0.57 | – | 48,865 |
| Wolverine (.NET, Redis) | 3 | 25,218–30,489 | 26,141 | 2.2 | 6.0 | 0.10 | 1,798 | – | 1.00 | 82.3 | 11.5 | 0.16 | 1,806 | 4,255 |
| BullMQ .NET (PG) | 3 | 2,472–2,644 | 2,633 | 21.9 | 43.7 | 1.0 | 1,793 | 2,076 | – | 107 | 150 | 1.1 | 1,826 | 10,792 |
| BullMQ .NET (Redis) | 3 | 15,131–21,257 | 19,447 | 2.8 | 7.4 | 0.11 | 1,458 | – | 9.0 | 138 | 53.3 | 0.13 | 1,460 | 1,774 |
| River (Go, PG) | 3 | 8,732–9,238 | 9,164 | 6.7 | 11.3 | 0.34 | 3,312 | 1,839 | – | 88.8 | 210 | 0.34 | 3,317 | 10,620 |
| pg-boss (Node, PG) | 3 | 4,584–4,737 | 4,614 | 11.7 | 47.1 | 0.78 | 4,626 | 1,933 | – | 49.0 | 292 | 0.81 | 4,636 | 7,263 |
| BullMQ (Node, Redis) | 3 | 19,440–20,353 | 19,828 | 3.2 | 6.3 | 0.09 | 1,493 | – | 9.0 | 93.5 | 70.9 | 0.10 | 1,494 | 3,518 |
| Laravel for Rust (Redis) | 3 | 20,284–21,786 | 21,186 | 3.1 | 3.7 | – | – | – | – | 52.8 | 42.0 | 0.05 | 1,486 | 1,724 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 60995
  bar [1410.6, 4512.9, 5226, 17342.6, 17686.9, 55449.7, 46421.0, 17938.1, 48899.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 1,308–1,420 | 1,411 | 0.82 | 1,649 | 3,442 | – | 24.4 | 91.0 | 0.87 | 1,747 | 8,235 |
| Runwick SQLite | 3 | 4,431–4,584 | 4,513 | 0.28 | – | – | – | 126 | – | 0.30 | – | 15,787 |
| Runwick Redis | 3 | 5,070–5,330 | 5,226 | 0.27 | 1,889 | – | 4.2 | 81.8 | 50.0 | 0.31 | 1,891 | 2,766 |
| BullMQ .NET (PG) | 3 | 16,714–17,393 | 17,343 | 0.07 | 1,376 | 2,006 | – | 63.7 | 53.8 | 0.10 | 1,392 | 2,282 |
| BullMQ .NET (Redis) | 3 | 16,333–18,332 | 17,687 | 0.12 | 1,555 | – | 9.0 | 137 | 58.0 | 0.14 | 1,556 | 1,864 |
| River (Go, PG) | 3 | 53,009–56,539 | 55,450 | 0.02 | 2,316 | 1,793 | – | 52.2 | 76.9 | 0.03 | 2,318 | 4,112 |
| pg-boss (Node, PG) | 3 | 45,807–47,071 | 46,421 | 0.02 | 1,005 | 1,601 | – | 32.8 | 77.3 | 0.04 | 1,061 | 3,880 |
| BullMQ (Node, Redis) | 3 | 17,894–18,042 | 17,938 | 0.07 | 1,430 | – | 9.0 | 59.4 | 66.0 | 0.08 | 1,430 | 3,654 |
| Laravel for Rust (Redis) | 3 | 47,281–50,633 | 48,900 | – | – | – | – | 26.3 | 46.8 | 0.02 | 1,221 | 1,398 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 52381
  bar [1250.7, 4540.3, 5275, 11193.4, 14942.5, 43688.3, 35645.1, 17509, 47619.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 1,250–1,261 | 1,251 | 0.90 | 1,651 | 3,414 | – | 22.4 | 90.6 | 0.95 | 1,748 | 7,775 |
| Runwick SQLite | 3 | 4,463–4,568 | 4,540 | 0.28 | – | – | – | 126 | – | 0.29 | – | 16,036 |
| Runwick Redis | 3 | 5,105–5,354 | 5,275 | 0.26 | 1,889 | – | 4.2 | 81.7 | 52.4 | 0.31 | 1,891 | 3,020 |
| BullMQ .NET (PG) | 3 | 11,099–11,496 | 11,193 | 0.11 | 1,387 | 2,316 | – | 57.4 | 61.5 | 0.14 | 1,402 | 2,666 |
| BullMQ .NET (Redis) | 3 | 13,073–16,019 | 14,942 | 0.14 | 1,580 | – | 9.0 | 140 | 46.6 | 0.15 | 1,580 | 1,831 |
| River (Go, PG) | 3 | 36,378–44,443 | 43,688 | 0.03 | 2,316 | 1,784 | – | 67.9 | 66.8 | 0.04 | 2,323 | 4,257 |
| pg-boss (Node, PG) | 3 | 35,216–38,686 | 35,645 | 0.03 | 1,080 | 1,590 | – | 31.6 | 73.9 | 0.04 | 1,088 | 3,896 |
| BullMQ (Node, Redis) | 3 | 17,358–17,673 | 17,509 | 0.07 | 1,431 | – | 9.0 | 55.6 | 61.5 | 0.07 | 1,431 | 3,501 |
| Laravel for Rust (Redis) | 3 | 43,573–49,505 | 47,619 | – | – | – | – | 26.3 | 55.3 | 0.02 | 1,220 | 1,467 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (jobs finished/s)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 10409
  bar [1310.5, 2369.5, 2026.5, 77.7, 1436.1, 7430.6, 934.7, 8533.4, 8685.1, 6265.7, 9462.5, 1208.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 1,300–1,319 | 1,310 | 1,310 | 1,310 | 100 | 1.6 | 3,745 | 7,841 | – | 65.9 | 166 | 721 | 2.3 | 5,496 | 28,027 |
| Runwick SQLite | 3 | 2,363–2,387 | 2,370 | 2,369 | 2,369 | 100 | 0.63 | – | – | – | 150 | – | – | 0.95 | – | 56,012 |
| Runwick Redis | 3 | 1,997–2,032 | 2,026 | 2,026 | 2,026 | 100 | 0.90 | 3,881 | – | 13.8 | 99.4 | 66.8 | 173 | 1.2 | 5,973 | 9,031 |
| Wolverine (.NET, PG) | 3 | 77.6–77.8 | 77.7 | 78.0 | 77.7 | 100 | 0.99 | 1,857 | 3,603 | – | 6.9 | 5.8 | 422 | 1.7 | 4,421 | 37,907 |
| Wolverine (.NET, SQLite) | 3 | 1,238–1,446 | 1,436 | 1,602 | 1,436 | 100 | 0.67 | – | – | – | 85.1 | – | – | 1.1 | – | 60,231 |
| Wolverine (.NET, Redis) | 3 | 3,878–8,227 | 7,431 | 11,031 | 7,429 | 100 | 0.31 | 1,882 | – | 1.1 | 81.1 | 9.8 | 81.2 | 0.51 | 3,712 | 7,984 |
| BullMQ .NET (PG) | 3 | 914–960 | 935 | 935 | 935 | 99.9 | 3.4 | 3,419 | 4,075 | – | 37.7 | 261 | 510 | 3.5 | 4,813 | 11,173 |
| BullMQ .NET (Redis) | 3 | 3,268–9,119 | 8,533 | 8,532 | 8,532 | 100 | 0.23 | 2,033 | – | 27.9 | 151 | 62.7 | 83.0 | 0.39 | 3,596 | 3,653 |
| River (Go, PG) | 3 | 8,491–8,860 | 8,685 | 8,685 | 8,685 | 100 | 0.11 | 2,634 | 3,994 | – | 45.4 | 55.8 | 368 | 0.13 | 3,776 | 13,065 |
| pg-boss (Node, PG) | 3 | 6,227–6,277 | 6,266 | 6,266 | 6,266 | 100 | 0.17 | 1,762 | 3,031 | – | 29.9 | 76.7 | 363 | 0.21 | 2,821 | 11,945 |
| BullMQ (Node, Redis) | 3 | 8,979–9,654 | 9,462 | 9,461 | 9,461 | 100 | 0.15 | 2,063 | – | 27.9 | 58.1 | 77.4 | 87.8 | 0.23 | 3,497 | 7,169 |
| Laravel for Rust (Redis) | 3 | 1,206–1,218 | 1,208 | 1,208 | – | 100 | – | – | – | – | 26.2 | 22.6 | 96.1 | 0.42 | 3,416 | 10,362 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 20923
  bar [2300.6, 2825.9, 3121.6, 77.8, 1438.7, 9720.3, 815.7, 10315.5, 19021.0, 9672.0, 11083, 1226.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 2,263–2,309 | 2,301 | 2,301 | 2,301 | 100 | 1.3 | 3,593 | 8,083 | – | 84.2 | 216 | 726 | 2.0 | 5,345 | 26,498 |
| Runwick SQLite | 3 | 2,581–2,891 | 2,826 | 2,826 | 2,824 | 100 | 0.55 | – | – | – | 152 | – | – | 0.86 | – | 43,072 |
| Runwick Redis | 3 | 3,075–3,144 | 3,122 | 3,122 | 3,122 | 100 | 0.65 | 3,667 | – | 9.2 | 102 | 70.2 | 173 | 0.99 | 5,759 | 7,356 |
| Wolverine (.NET, PG) | 3 | 77.6–77.9 | 77.8 | 78.1 | 77.8 | 100 | 0.98 | 1,830 | 3,638 | – | 6.8 | 6.0 | 454 | 1.7 | 4,398 | 36,755 |
| Wolverine (.NET, SQLite) | 3 | 1,374–1,557 | 1,439 | 1,602 | 1,439 | 100 | 0.64 | – | – | – | 84.5 | – | – | 1.1 | – | 60,005 |
| Wolverine (.NET, Redis) | 3 | 9,492–9,774 | 9,720 | 19,139 | 9,718 | 100 | 0.23 | 1,857 | – | 1.1 | 97.4 | 10.6 | 83.6 | 0.45 | 3,683 | 6,426 |
| BullMQ .NET (PG) | 3 | 758–945 | 816 | 816 | 816 | 99.8 | 3.9 | 3,496 | 4,151 | – | 36.5 | 271 | 726 | 4.0 | 4,890 | 9,232 |
| BullMQ .NET (Redis) | 3 | 9,977–11,466 | 10,316 | 10,315 | 10,315 | 100 | 0.18 | 2,008 | – | 27.9 | 131 | 61.0 | 93.2 | 0.32 | 3,529 | 3,304 |
| River (Go, PG) | 3 | 33.3–19,907 | 19,021 | 19,021 | 19,021 | 100 | 0.10 | 2,619 | 4,002 | – | 73.1 | 98.8 | 358 | 0.12 | 3,760 | 12,481 |
| pg-boss (Node, PG) | 3 | 9,649–9,815 | 9,672 | 9,672 | 9,672 | 100 | 0.11 | 1,583 | 3,137 | – | 32.5 | 78.6 | 370 | 0.15 | 2,642 | 10,514 |
| BullMQ (Node, Redis) | 3 | 11,007–11,120 | 11,083 | 11,080 | 11,080 | 100 | 0.15 | 2,046 | – | 27.9 | 64.3 | 81.9 | 97.7 | 0.22 | 3,479 | 6,432 |
| Laravel for Rust (Redis) | 3 | 1,192–1,230 | 1,226 | 1,226 | – | 100 | – | – | – | – | 26.2 | 22.7 | 78.9 | 0.42 | 3,422 | 10,514 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 110
  bar [99.8, 99.8, 100, 71.4, 87.7, 99, 100, 100, 99.8, 99.8, 100, 100.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 99.8–99.9 | 99.8 | 57.8 | 85.4 | 100 | 35.1 | 104 | 53.6 | 606 | 9.2 | 9,346 |
| Runwick SQLite | 3 | 99.8–99.9 | 99.8 | 52.6 | 76.5 | 100 | 36.2 | 83.2 | – | – | 3.7 | – |
| Runwick Redis | 3 | 99.9–100 | 100 | 27.5 | 53.4 | 100 | 33.2 | 91.2 | 12.1 | 163 | 4.7 | 7,847 |
| Wolverine (.NET, PG) | 3 | 71.4–71.8 | 71.4 | 7,959 | 11,802 | 100 | 14.6 | 259 | 5.1 | 391 | 3.2 | 5,353 |
| Wolverine (.NET, SQLite) | 3 | 87.5–87.7 | 87.7 | 2,580 | 5,009 | 100 | 18.3 | 259 | – | – | 2.5 | – |
| Wolverine (.NET, Redis) | 3 | 99.0–99.1 | 99.0 | 486 | 986 | 100 | 13.6 | 236 | 1.6 | 81.4 | 1.8 | 3,967 |
| BullMQ .NET (PG) | 3 | 100–100 | 100 | 5.0 | 6.0 | 100 | 33.9 | 67.2 | 45.5 | 543 | 8.2 | 13,726 |
| BullMQ .NET (Redis) | 3 | 100–100 | 100 | 1.0 | 3.0 | 100 | 19.7 | 59.9 | 5.1 | 65.9 | 2.5 | 6,032 |
| River (Go, PG) | 3 | 99.8–99.8 | 99.8 | 125 | 246 | 100 | 7.2 | 17.3 | 6.2 | 357 | 1.3 | 6,797 |
| pg-boss (Node, PG) | 3 | 99.8–100.0 | 99.8 | 253 | 499 | 100 | 3.9 | 86.0 | 7.0 | 350 | 1.1 | 6,256 |
| BullMQ (Node, Redis) | 3 | 100–100 | 100 | 2.0 | 3.0 | 100 | 8.0 | 131 | 6.7 | 61.7 | 1.5 | 6,018 |
| Laravel for Rust (Redis) | 3 | 100–100 | 100 | 1.0 | 2.0 | 100 | 6.2 | 60.1 | 4.4 | 62.9 | 1.1 | 4,723 |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 550
  bar [499.6, 499.5, 499.6, 427.7, 485.3, 166.3, 499.8, 499.2, 491.7, 499.9, 499.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 500–500 | 500 | 401 | 2,654 | 100 | 73.0 | 120 | 268 | 789 | 7.1 | 7,401 |
| Runwick SQLite | 3 | 499–500 | 500 | 43.4 | 75.5 | 100 | 97.5 | 96.4 | – | – | 2.0 | – |
| Runwick Redis | 3 | 500–500 | 500 | 9.3 | 77.9 | 100 | 93.3 | 112 | 55.2 | 165 | 3.1 | 7,709 |
| Wolverine (.NET, SQLite) | 3 | 400–431 | 428 | 3,070 | 5,529 | 100 | 46.9 | 311 | – | – | 1.4 | – |
| Wolverine (.NET, Redis) | 3 | 485–486 | 485 | 497 | 991 | 100 | 27.6 | 247 | 4.5 | 78.8 | 0.77 | 3,886 |
| BullMQ .NET (PG) | 2 of 3 | 166–166 | 166 | 7.0 | 906 | 100.0 | 26.6 | 75.8 | 74.8 | 466 | 6.2 | 9,328 |
| BullMQ .NET (Redis) | 3 | 500–500 | 500 | 1.0 | 5.0 | 100 | 80.8 | 73.4 | 23.2 | 74.6 | 2.1 | 5,785 |
| River (Go, PG) | 3 | 499–499 | 499 | 80.3 | 203 | 100 | 26.1 | 17.6 | 26.2 | 354 | 1.1 | 6,743 |
| pg-boss (Node, PG) | 3 | 492–492 | 492 | 258 | 503 | 100 | 8.7 | 142 | 29.7 | 352 | 0.79 | 6,167 |
| BullMQ (Node, Redis) | 3 | 500–500 | 500 | 1.0 | 2.0 | 100 | 19.3 | 139 | 21.8 | 74.6 | 0.84 | 5,731 |
| Laravel for Rust (Redis) | 3 | 500–500 | 500 | 1.0 | 3.0 | 100 | 26.1 | 60.4 | 18.2 | 74.7 | 0.95 | 4,611 |

## cpu · drain-w16

Process a ready backlog with 16 worker slots (jobs finished/s)

```mermaid
xychart-beta
  title "cpu drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 105
  bar [44.3, 31.6, 51.4, 53.2, 42.8, 53.6, 52.5, 46.8, 95.2, 13.3, 11.7, 85.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 39.6–44.5 | 44.3 | 44.3 | 44.3 | 100 | 88.0 | 4,744 | 7,795 | – | 346 | 16.9 | 196 | 91.6 | 11,426 | 73,400 |
| Runwick SQLite | 3 | 28.4–32.1 | 31.6 | 31.6 | 31.6 | 100 | 124 | – | – | – | 377 | – | – | 126 | – | 76,124 |
| Runwick Redis | 3 | 37.8–52.7 | 51.4 | 51.4 | 51.4 | 100 | 75.7 | 4,089 | – | 15.2 | 361 | 3.7 | 26.1 | 77.7 | 6,366 | 7,885 |
| Wolverine (.NET, PG) | 3 | 51.3–55.4 | 53.2 | 64.9 | 53.2 | 100 | 64.0 | 2,741 | 3,496 | – | 318 | 9.5 | 133 | 67.4 | 6,098 | 29,368 |
| Wolverine (.NET, SQLite) | 3 | 40.7–43.9 | 42.8 | 47.8 | 42.8 | 100 | 86.1 | – | – | – | 348 | – | – | 87.9 | – | 56,125 |
| Wolverine (.NET, Redis) | 3 | 43.5–53.6 | 53.6 | 72.2 | 53.6 | 100 | 67.5 | 2,040 | – | 1.4 | 205 | 0.70 | 10.6 | 69.2 | 3,909 | 6,636 |
| BullMQ .NET (PG) | 3 | 50.2–52.6 | 52.5 | 52.5 | 52.5 | 100 | 74.3 | 3,618 | 3,749 | – | 349 | 10.7 | 181 | 75.9 | 5,767 | 27,750 |
| BullMQ .NET (Redis) | 3 | 46.1–47.2 | 46.8 | 46.8 | 46.8 | 100 | 83.5 | 2,417 | – | 26.4 | 382 | 1.9 | 12.3 | 84.5 | 7,089 | 12,616 |
| River (Go, PG) | 3 | 93.0–95.2 | 95.2 | 95.2 | 95.2 | 100 | 39.9 | 2,752 | 3,857 | – | 364 | 6.3 | 124 | 40.4 | 4,047 | 21,217 |
| pg-boss (Node, PG) | 3 | 12.9–13.3 | 13.3 | 13.3 | 13.3 | 100 | 82.2 | 1,824 | 3,274 | – | 109 | 0.90 | 127 | 83.0 | 3,122 | 20,101 |
| BullMQ (Node, Redis) | 3 | 11.4–11.7 | 11.7 | 11.7 | 11.7 | 100 | 99.0 | 2,242 | – | 26.4 | 115 | 0.80 | 12.2 | 99.6 | 3,918 | 10,691 |
| Laravel for Rust (Redis) | 3 | 83.2–85.4 | 85.2 | 85.2 | – | 100 | – | – | – | – | 389 | 2.3 | 13.2 | 46.3 | 3,723 | 32,604 |

## cpu · steady-4

4 CPU-heavy jobs/s arriving for 60 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "cpu steady-4: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis", "wolverine-pg", "wolverine-sqlite", "wolverine-redis", "bullmq-dotnet-pg", "bullmq-dotnet-redis", "river", "pgboss", "bullmq", "laravel-rust"]
  y-axis "jobs/s" 0 --> 4
  bar [4, 4, 4, 3.9, 3.8, 4, 4, 4, 3.9, 4.0, 4, 4.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 3 | 4.0–4.0 | 4.0 | 100 | 133 | 100 | 28.4 | 95.5 | 6.1 | 160 | 87.9 | 24,434 |
| Runwick SQLite | 3 | 4.0–4.0 | 4.0 | 120 | 159 | 100 | 40.3 | 80.1 | – | – | 102 | – |
| Runwick Redis | 3 | 4.0–4.0 | 4.0 | 57.7 | 96.5 | 100 | 29.5 | 81.7 | 1.5 | 26.3 | 78.3 | 13,933 |
| Wolverine (.NET, PG) | 3 | 3.9–3.9 | 3.9 | 2,689 | 5,046 | 100 | 24.5 | 225 | 0.90 | 127 | 72.4 | 7,544 |
| Wolverine (.NET, SQLite) | 3 | 3.8–3.8 | 3.8 | 2,782 | 5,095 | 100 | 32.2 | 226 | – | – | 94.3 | – |
| Wolverine (.NET, Redis) | 3 | 4.0–4.0 | 4.0 | 370 | 871 | 100 | 19.6 | 214 | 0.40 | 11.0 | 54.9 | 5,554 |
| BullMQ .NET (PG) | 3 | 4.0–4.0 | 4.0 | 57.0 | 78.0 | 100 | 24.9 | 63.2 | 1.8 | 131 | 68.0 | 15,290 |
| BullMQ .NET (Redis) | 3 | 4.0–4.0 | 4.0 | 50.0 | 56.0 | 100 | 21.8 | 56.0 | 0.90 | 12.5 | 57.2 | 7,164 |
| River (Go, PG) | 3 | 3.9–3.9 | 3.9 | 42.2 | 291 | 100 | 15.4 | 16.7 | 0.90 | 124 | 41.0 | 7,989 |
| pg-boss (Node, PG) | 3 | 4.0–4.0 | 4.0 | 402 | 575 | 100 | 33.7 | 103 | 1.1 | 125 | 87.5 | 9,020 |
| BullMQ (Node, Redis) | 3 | 4.0–4.0 | 4.0 | 90.0 | 105 | 100 | 40.8 | 136 | 0.80 | 12.6 | 105 | 7,075 |
| Laravel for Rust (Redis) | 3 | 4.0–4.0 | 4.0 | 31.0 | 32.0 | 100 | 12.1 | 59.2 | 0.60 | 13.2 | 32.7 | 5,076 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 339 → 2,074 (River) | 814 → 8,198 (River) | 808 → 8,247 (River) | 1,411 → 49,905 (River) | 1,251 → 39,320 (River) | 1,310 → 7,817 (River) | 2,301 → 17,119 (River) |
| Redis | 714 → 2,909 (BullMQ) | 2,041 → 17,062 (Wolverine) | 2,204 → 23,527 (Wolverine) | 5,226 → 16,144 (BullMQ) | 5,275 → 15,758 (BullMQ) | 2,026 → 8,516 (BullMQ) | 3,122 → 9,975 (BullMQ) |
| SQLite | 1,006 → 1,844 (Wolverine) | 2,049 → 1,764 (Wolverine) | 2,031 → 1,808 (Wolverine) | 4,513 → – | 4,540 → – | 2,370 → 1,292 (Wolverine) | 2,826 → 1,295 (Wolverine) |

## Incomplete rounds

Reported, never counted in a median: the store did not agree with the harness that every accepted job finished.

| Library | Test | Round | What the store holds | How far it got |
|---|---|---:|---|---|
| BullMQ .NET (PG) | normal steady-500 | 1 | succeeded 12062 failed 215 unfinished 2652 of 14929 | – |
| Celery (Python, Redis) | normal drain-w16 | 1 | no store counts | – |
| Celery (Python, Redis) | cpu drain-w16 | 1 | no store counts | – |
| Celery (Python, Redis) | cpu drain-w16 | 2 | no store counts | – |
| Celery (Python, Redis) | normal drain-w16 | 2 | no store counts | – |
| Celery (Python, Redis) | cpu drain-w16 | 3 | no store counts | – |
| Celery (Python, Redis) | normal drain-w16 | 3 | no store counts | – |
| Celery (Python, Redis) | normal drain-w64 | 1 | no store counts | – |
| Celery (Python, Redis) | normal drain-w64 | 2 | no store counts | – |
| Celery (Python, Redis) | normal drain-w64 | 3 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c1 | 1 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c1 | 2 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c1 | 3 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c16 | 1 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c16 | 2 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c16 | 3 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c64 | 1 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c64 | 2 | no store counts | – |
| Celery (Python, Redis) | normal enqueue-c64 | 3 | no store counts | – |
| Celery (Python, Redis) | normal steady-100 | 1 | no store counts | – |
| Celery (Python, Redis) | normal steady-100 | 2 | no store counts | – |
| Celery (Python, Redis) | normal steady-100 | 3 | no store counts | – |
| Celery (Python, Redis) | cpu steady-4 | 1 | no store counts | – |
| Celery (Python, Redis) | cpu steady-4 | 2 | no store counts | – |
| Celery (Python, Redis) | cpu steady-4 | 3 | no store counts | – |
| Celery (Python, Redis) | normal steady-500 | 1 | no store counts | – |
| Celery (Python, Redis) | normal steady-500 | 2 | no store counts | – |
| Celery (Python, Redis) | normal steady-500 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal bulk | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal bulk | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal bulk | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal bulk-100 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal bulk-100 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal bulk-100 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal drain-w16 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | cpu drain-w16 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal drain-w16 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | cpu drain-w16 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | cpu drain-w16 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal drain-w64 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal drain-w64 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c1 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c1 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c1 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c16 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c16 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c16 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c64 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c64 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal enqueue-c64 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal steady-100 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal steady-100 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal steady-100 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | cpu steady-4 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | cpu steady-4 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | cpu steady-4 | 3 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal steady-500 | 1 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal steady-500 | 2 | no store counts | – |
| Laravel Horizon (PHP, Redis) | normal steady-500 | 3 | no store counts | – |
| Wolverine (.NET, PG) | normal steady-500 | 1 | succeeded 6760 failed 0 unfinished 8231 of 14991 | – |
| Wolverine (.NET, PG) | normal steady-500 | 2 | succeeded 6760 failed 0 unfinished 8229 of 14989 | – |
| Wolverine (.NET, PG) | normal steady-500 | 3 | succeeded 6760 failed 0 unfinished 8227 of 14987 | – |

**Not applicable:** celery bulk, celery bulk-100, wolverine-pg bulk, wolverine-pg bulk-100, wolverine-redis bulk, wolverine-redis bulk-100, wolverine-sqlite bulk, wolverine-sqlite bulk-100 (no bulk-enqueue API).

**Failed runs** (see that job's artifact logs): horizon/normal/drain-w16, horizon/normal/drain-w64

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| bullmq | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| bullmq-dotnet-pg | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| bullmq-dotnet-pg | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| bullmq-dotnet-redis | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| bullmq-dotnet-redis | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| bullmq | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| celery | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| celery | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| horizon | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| horizon | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| laravel-rust | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| laravel-rust | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| pgboss | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| pgboss | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| river | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| river | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| runwick-pg | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| runwick-pg | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| runwick-redis | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| runwick-redis | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| runwick-sqlite | v0.1.5-144-g984ef379 | **NO** | - | – |  |
| runwick-sqlite | v0.1.5-144-g984ef379 | **NO** | - | – |  |
| wolverine-pg | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| wolverine-pg | v0.1.5-144-g984ef379 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| wolverine-redis | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| wolverine-redis | v0.1.5-144-g984ef379 | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| wolverine-sqlite | v0.1.5-144-g984ef379 | **NO** | - | – |  |
| wolverine-sqlite | v0.1.5-144-g984ef379 | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| bullmq--cpu | bullmq 6.7.2 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| bullmq--normal | bullmq 6.7.2 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| bullmq-dotnet-pg--cpu | bullmq-dotnet 1.3.7 (postgres) | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 984ef379 |
| bullmq-dotnet-pg--normal | bullmq-dotnet 1.3.7 (postgres) | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 984ef379 |
| bullmq-dotnet-redis--cpu | bullmq-dotnet 1.3.7 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| bullmq-dotnet-redis--normal | bullmq-dotnet 1.3.7 (redis) | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 984ef379 |
| celery--cpu | celery 5.5.3 (redis broker, prefork) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| celery--normal | celery 5.5.3 (redis broker, prefork) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| horizon--cpu | laravel-horizon 5.50.1 (framework 13.45.0, php 8.4.28, phpredis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| horizon--normal | laravel-horizon 5.50.1 (framework 13.45.0, php 8.4.28, phpredis) | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 984ef379 |
| laravel-rust--cpu | laravel-rust 0.2.0 (Rust, redis queue driver) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| laravel-rust--normal | laravel-rust 0.2.0 (Rust, redis queue driver) | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 984ef379 |
| pgboss--cpu | pg-boss 12.38.0 | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 984ef379 |
| pgboss--normal | pg-boss 12.38.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| river--cpu | river v0.50.0 | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | 984ef379 |
| river--normal | river v0.50.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| runwick-pg--cpu | runwick v0.1.5-144-g984ef379 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| runwick-pg--normal | runwick v0.1.5-144-g984ef379 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| runwick-redis--cpu | runwick v0.1.5-144-g984ef379 | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 984ef379 |
| runwick-redis--normal | runwick v0.1.5-144-g984ef379 | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | 984ef379 |
| runwick-sqlite--cpu | runwick v0.1.5-144-g984ef379 | Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz | 4 | 15,982 | 984ef379 |
| runwick-sqlite--normal | runwick v0.1.5-144-g984ef379 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| wolverine-pg--cpu | wolverine 6.65.1 (postgres) | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 984ef379 |
| wolverine-pg--normal | wolverine 6.65.1 (postgres) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| wolverine-redis--cpu | wolverine 6.65.1 (redis) | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 984ef379 |
| wolverine-redis--normal | wolverine 6.65.1 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| wolverine-sqlite--cpu | wolverine 6.65.1 (sqlite) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 984ef379 |
| wolverine-sqlite--normal | wolverine 6.65.1 (sqlite) | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | 984ef379 |
