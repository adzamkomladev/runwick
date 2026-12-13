WF21 / WF23 / WF43 evidence run (evid2)
=======================================
Repo: /root/work/Spindle
Branch: workflows/b0
HEAD: fa6c1df7 Merge WF22 B fix: SQLite workflow group commit, durable attribute order on every store
Run started 2026-12-13 11:39:52 +01:00, all three scripts finished 11:52:54 +01:00.
Session: 4e0fca4c-863d-4c46-b89e-78afc8c3ba73. Ran as root.

Summary: 8 of 9 script/store runs PASS. WF21 on PostgreSQL FAILs one check
("no workflow table, index, constraint or function is missing"), because the
script's own catalog query errors in psql; the other two WF21 stores PASS, and
every WF23 and WF43 store PASSes. WF43 recorded no egress at all: 27 strace
files, 65 inet connect/send calls, every address 127.0.0.1.


1. Preconditions
----------------
Tools, all already present, so nothing was installed with apt-get:
  docker /usr/bin/docker, jq /usr/bin/jq, curl /usr/bin/curl,
  python3 /usr/bin/python3, unzip /usr/bin/unzip, strace /usr/bin/strace.
dotnet: /root/.dotnet/dotnet (SDK 10.0.403). 8 CPUs, 23 GiB RAM, 91 GiB free on /.
Inputs: $HOME/.cache/runwick-wf22/control-v0.3.0/artifacts/packages (v0.3.0
feed) present; artifacts/packages present from the WF21 pack step.

Benchmark guard. Before starting I ran the literal check
  pgrep -af 'w22\.dll|Runwick\.Workloads'
at 11:39:36. It returned exactly one line, PID 1118409, and that line is this
session's own launcher shell:
  /bin/bash -c source /root/.claude/shell-snapshots/... && ... sleep 120; pgrep -af "w22.dll|wf22.sh|Runwick.Workloads|/root/bn"; ... /root/.opencode/bin/opencode run ...
i.e. a self-match: the pattern text occurs in its own command line. No workload
process was running. I verified separately:
  ps -eo pid,ppid,etime,args | grep -E '(^|/)(w22|cand|bn/)|w22\.dll|Runwick\.Workloads'
  -> no match;
  `dotnet` processes: only long-lived idle MSBuild nodes and a `dotnet run
  --launch-profile http` dev server, no Runwick workload;
  /root/bn/run-all2.sh and `run-all2` driver: no process;
  /root/wf22-logs/: last write 11:35 (sqlite-e.log), no DONE-ALL, no activity
  during this run;
  load average 0.96 / 1.94 / 2.49 and falling.
The earlier attempt (evid2-aborted-report.md, 11:33) correctly aborted because a
real campaign with a renamed binary (dotnet /root/bn/cand/w22.dll) was running;
that campaign had stopped by 11:35. Because the only hit of the literal check
was the launcher's own command line and no benchmark existed, I did not abort;
I ran the three scripts. No other benchmark was started or seen during the run.


2. Commands (exactly as specified, one at a time, in this order)
----------------------------------------------------------------
1. OLD_FEED=$HOME/.cache/runwick-wf22/control-v0.3.0/artifacts/packages bash eng/rehearse-wf21.sh all
2. SKIP_PACK=1 bash eng/smoke-package-install.sh wf23 all
3. SKIP_PACK=1 bash eng/wf43.sh all
No other variable was set for WF21. Logs:
  evid2-logs/wf21.log (rc=1), evid2-logs/wf23.log (rc=0), evid2-logs/wf43.log (rc=0).
Each script ran all three stores in one pass; none stopped part-way, so no
per-store rerun was needed. Evidence: docs/reports/evidence/{wf21,wf23,wf43}/.


3. Results per script and store
-------------------------------
script  store     result  runtime   note
WF21    postgres  FAIL    2m43s     1 failed check (see 4)
WF21    sqlite    PASS    2m30s     -
WF21    redis     PASS    2m40s     -
   WF21 whole script: 9m34s (574 s), exit 1.
WF23    postgres  PASS    0m19s     -
WF23    sqlite    PASS    0m14s     -
WF23    redis     PASS    0m14s     -
   WF23 whole script: 1m11s (71 s), exit 0.
WF43    postgres  PASS    0m20s     -
WF43    sqlite    PASS    0m49s     -
WF43    redis     PASS    0m16s     -
   WF43 whole script: 1m34s (94 s), exit 0.

Per-store runtimes are measured from each store's "== ... <store>:" header
timestamp in its log.txt to the next store's header (and to the script end for
the last store); the whole-script times come from the driver's start/end
timestamps. Verdicts are the "Verdict:" lines of each summary.md:
  wf21/postgres  Verdict: **FAIL, 1 checks**
  wf21/sqlite    Verdict: **PASS**
  wf21/redis     Verdict: **PASS**
  wf23/{postgres,sqlite,redis}  Verdict: **PASS**
  wf43/{postgres,sqlite,redis}  Verdict: **PASS**
WF23 and WF43 have no failed check: `grep '^- FAIL'` on all six summary.md
files returns nothing.


4. WF21 PostgreSQL failed check (verbatim)
------------------------------------------
The only failed check in the whole run is in
docs/reports/evidence/wf21/postgres/summary.md. Copied exactly, with the 15
lines before it from that file:

- PASS drained: a new v0.3.0 process is refused at startup (admission closed)
- PASS runbook step 3: status shows the killed worker's lease (abandoned, it expires)
- PASS runbook step 1, with every process stopped: backup
- PASS maintenance (v0.3.0 CLI)
- PASS maintenance: a new v0.3.0 process is refused at startup
- PASS an injected failure makes the new migrate fail with the documented code
- PASS the failed migration leaves the store at revision 33
- PASS reopened, the store is usable by v0.3.0: a new job runs (written after the backup)
- PASS drain and maintenance again before the real migration
- PASS runbook step 4: the new CLI migrates in place
- PASS the store is at revision 34 with the same store ID
- PASS runbook step 5: reopen (new CLI)
- PASS the v0.3.0 binary is refused at revision 34
- PASS the v0.3.0 CLI's migrate answers migration_unknown
- PASS every job survives and finishes on the new binary (finished, pending, scheduled, the killed worker's, the after-backup one)
- FAIL no workflow table, index, constraint or function is missing: the upgraded schema equals a fresh migration

The log for that check (wf21/postgres/log.txt, lines 90-97) shows the cause: the
fresh migration succeeded, then the upgraded catalog query itself failed in psql:

--- no workflow table, index, constraint or function is missing: the upgraded schema equals a fresh migration
fresh migrate: {"schemaVersion":1,"command":"migrate","ok":true,"result":{"storeId":"8dec0fd4-fd43-445c-8537-d15318bb909b","schemaRevision":34,"appliedPhases":["0001_layout2:expand","0001_layout2:validate","0001_layout2:activate","0002_workflows:expand","0002_workflows:validate","0002_workflows:activate"]},"error":null,"commandId":null,"revisions":{},"nextActions":[],"cli":{"version":"0.3.0","context":null,"url":null}}
ERROR:  operator is not unique: unknown || "char"
LINE 1: SELECT 'relation ' || c.relkind || ' ' || c.relname FROM pg_...
                           ^
HINT:  Could not choose a best candidate operator. You might need to add explicit type casts.
reading the upgraded catalog failed
--- the new CLI's doctor passes on the upgraded store

So this is a failure to read the catalog (the `|| c.relkind` expression has no
unambiguous operator under PostgreSQL 18), not a reported schema difference:
schema-upgraded.txt is 0 bytes and the diff was never produced. Everything
before and after the check passed, including the equivalent check on SQLite and
Redis.

PostgreSQL schema-diff.txt: the file does NOT exist
(docs/reports/evidence/wf21/postgres/schema-diff.txt is absent;
schema-upgraded.txt exists and is empty, 0 bytes), so there is no content to
copy into this report. The script's files there are: ids.txt, log.txt,
schema-upgraded.txt, seed.txt, summary.md, wf-start.txt.


5. Redis intent_pending retry and AOF-profile refusal
-----------------------------------------------------
Neither failed.
- intent_pending: PASS. Check "an injected failure makes the new migrate fail
  with the documented code" passed on Redis, with log.txt:
    {"schemaVersion":1,"command":"migrate","ok":false,...,"error":{"code":"intent_pending","message":"Application wf21 has a pending intent; let recovery finish and rerun.","retryable":false,...}}
    exit 1, code intent_pending (expected intent_pending)
  The real migration's retry loop (migrate_for_real, which retries
  intent_pending/migration_lock_* up to 18 times) did not have to retry: the
  injected intent was cleared and "runbook step 4: the new CLI migrates in
  place" succeeded on its first attempt. No retry error occurred.
- AOF-profile refusal: PASS. "a Redis without the AOF-always profile: migrate
  refuses and doctor does not pass" passed, with log.txt:
    migrate: exit 1 ... "error":{"code":"store_profile_mismatch","message":"The Redis server is outside the profile: appendonly=no",...}
    doctor: exit 1 ... {"name":"store.settings","status":"fail","detail":"store_profile_mismatch: appendonly=no (redis_version=8.2.13 appendonly=no appendfsync=everysec)"} ...
Both checks passed in this run on Redis; neither failure the task asked about
occurred.


6. WF43 egress capture: lines naming a non-loopback address
------------------------------------------------------------
None. There is no such line.
I re-ran the script's own detector over all captures after the run:
  27 strace files (9 per store: 1 host + 8 CLI runs)
  65 inet connect/sendto/sendmsg calls
  0 to a non-loopback address or DNS port 53
  distinct addresses seen: 127.0.0.1 only.
The per-store checks in log.txt read:
  wf43/postgres: 9 trace files, 21 inet connect/send calls, 0 to a non-loopback address or DNS
  wf43/sqlite:   9 trace files, 21 inet connect/send calls, 0 to a non-loopback address or DNS
  wf43/redis:    9 trace files, 23 inet connect/send calls, 0 to a non-loopback address or DNS
The capture files remain at docs/reports/evidence/wf43/<store>/strace-*.txt.
The Cloud check also passed on all three stores: no cloud/enrollment/
entitlement/license-key/billing text in config, environment, output or logs.


7. Cleanup
----------
- `docker ps -a --filter name=rw-ev-` listed no container (the scripts' EXIT
  traps had already removed their rw-ev-wf21-*/rw-ev-wf23-*/rw-ev-wf43-*
  holders); `docker ps -aq --filter name=rw-ev- | xargs -r docker rm -f` removed
  nothing. Nothing else was removed: every other container on the box belongs to
  other work.
- `dotnet build-server shutdown`: MSBuild server shut down successfully; VB/C#
  compiler server shut down successfully.
- Leftover OTLP receiver processes from the WF43 runs (python3 http.server on
  127.0.0.1:4318 inside the removed containers' netns) are sleeping, hold no
  host listener (ss shows nothing on 4318) and are outside the stated cleanup
  (they are not rw-ev- containers); they were left alone.


8. Repository state
-------------------
No product code, test or script was edited; no commit; branch unchanged
(workflows/b0). The pack step inside eng/rehearse-wf21.sh updated six generated
lock files (src/{Runwick,Runwick.Cli,Runwick.Contracts,Runwick.Postgres,
Runwick.Redis,Runwick.Sqlite}/packages.lock.json, adding
"net10.0/linux-x64": {}); I restored them to HEAD with `git checkout --`, so
`git status` shows the working tree clean apart from the new untracked evidence
directories (docs/reports/evidence/wf21/, wf23/, wf43/). The untracked
docs/reports/workflows-base.md (11:41) is not from these scripts and was left
untouched.
