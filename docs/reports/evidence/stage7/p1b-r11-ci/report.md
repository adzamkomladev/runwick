# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## Incomplete rounds

Reported, never counted in a median: the store did not agree with the harness that every accepted job finished.

| Library | Test | Round | What the store holds | How far it got |
|---|---|---:|---|---|
| Runwick PostgreSQL | normal long | 1 | succeeded 0 failed 0 unfinished 0 of 2303492 | – |
| Runwick PostgreSQL | normal long | 2 | succeeded 0 failed 0 unfinished 0 of 2277745 | – |
| Runwick PostgreSQL | normal long | 3 | succeeded 0 failed 0 unfinished 0 of 2320867 | – |
| Runwick PostgreSQL | normal long | 4 | succeeded 0 failed 0 unfinished 0 of 2270381 | – |
| Runwick PostgreSQL (base) | normal long | 1 | succeeded 0 failed 0 unfinished 0 of 2275291 | – |
| Runwick PostgreSQL (base) | normal long | 2 | succeeded 0 failed 0 unfinished 0 of 2221676 | – |
| Runwick PostgreSQL (base) | normal long | 3 | succeeded 0 failed 0 unfinished 0 of 2251600 | – |
| Runwick PostgreSQL (base) | normal long | 4 | succeeded 0 failed 0 unfinished 0 of 2254571 | – |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-225-g58ab996d | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-225-g58ab996d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 58ab996d |
| runwick-pg@base--normal | runwick v0.1.5-224-ge59a98cc | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | e59a98cc |
| writefloor-pg--normal | – | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 58ab996d |
