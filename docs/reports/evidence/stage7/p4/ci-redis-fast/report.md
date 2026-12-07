# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · drain-w1

Process a ready backlog with one worker slot

```mermaid
xychart-beta
  title "normal drain-w1: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 758
  bar [689.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 662–703 | 690 | 690 | 690 | 100 | 2.8 | 5,683 | – | 32.6 | 136 | 45.3 | 70.3 | 3.1 | 7,623 | 13,331 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 4094
  bar [3721.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,666–3,802 | 3,722 | 3,721 | 3,722 | 100 | 0.56 | 3,642 | – | 8.5 | 99.5 | 77.6 | 170 | 0.78 | 5,413 | 8,061 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 4646
  bar [4223.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 4,139–4,283 | 4,224 | 4,226 | 4,224 | 100 | 0.51 | 3,616 | – | 7.9 | 98.6 | 79.1 | 166 | 0.74 | 5,386 | 7,698 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | – | – | – | – | – | 3,722 → – | 4,224 → – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--claim-ahead 32 --claims-in-flight 2 --buffered-finish`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick Redis | normal drain-w1 | 690 | 440 | 1.568 | 1.514, 1.542, 1.598, 1.566, 1.598 | 1.514–1.598 |
| Runwick Redis | normal drain-w16 | 3,722 | 2,152 | 1.730 | 1.696, 1.718, 1.704, 1.724, 1.794 | 1.696–1.794 |
| Runwick Redis | normal drain-w64 | 4,224 | 3,344 | 1.263 | 1.269, 1.247, 1.236, 1.288, 1.276 | 1.236–1.288 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-309-gcfa90e2d | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-redis--normal | runwick v0.1.5-309-gcfa90e2d | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | cfa90e2d |
| runwick-redis@base--normal | runwick v0.1.5-309-gcfa90e2d | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | cfa90e2d |
| writefloor-redis--normal | – | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | cfa90e2d |
