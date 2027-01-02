# PostgreSQL checkpoint probe, 25 December 2026

What does saving one workflow step cost, and which change helps? Run `bash run.sh` (about 75 s, needs Docker; it starts and removes its own PostgreSQL 18 container).

**Solid result:** with `updated_at` in the `wf_runs_active_ix` index, 0% of run-row updates were done in place. Without it, and with 30% free space per page, 100% were. Log written per checkpoint fell by 17–18% in both runs.

**Direction only:** the speed columns. The host was very busy (load 18–40 on 8 cores), arms ran in a fixed order, and "today" itself moved from 1,233 to 2,601 checkpoints/s between runs.

**What it is not:** a Runwick benchmark. The workflow tables and indexes come from migration `0002_workflows.sql`. The jobs and gate tables are small stand-ins, the SQL is a simplified copy, full page writes and autovacuum are off, and there is no network delay. The grouped arm uses 2 clients with 16 runs per commit; the others use 16 clients.
