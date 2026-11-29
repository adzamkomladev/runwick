# R2 profile: Redis claim (ReserveAndBegin) and finish (FinishMany) cost, 1 / 8 / 32 jobs per call

Worktree /root/work/Spindle-stage4-r2 @ 1efe91d, product code untouched. Two disposable redis:8.2-alpine containers, both `--appendonly yes --appendfsync always --save ""`: r2prof-disk (port 57411, container disk) and r2prof-tmpfs (57412, `--tmpfs /data`). Ports 56411/56412 from the brief were already taken by other projects. Each cell = 40 calls per run, 3 runs, median shown with (min-max). Times are in-script os.clock CPU microseconds (not wall time), so host noise and fsync waits are not in them; "Redis evalsha us/call" is Redis's own per-call time from INFO commandstats (also excludes the fsync wait, which happens after the command).

Re-run note: the coordinator said another agent ran the whole Redis suite 21:48-21:52 local. My first set (21:44-21:45, with host load up to 12.6) was thrown away and everything below was re-run 22:09-23:05, gated on 1-min load <= 3 at the start of each run (end-of-run load 2.6-3.9). No run overlaps the 21:48-21:52 window. Old outputs kept in scratchpad/r2prof/old/.

What the tables mean. "Script total" = whole lean script from first line to return. Phases (production lean path, from lean marks I added in a scratch copy of the Lua dir, scratchpad/r2prof/lua, to time the reply-text and receipt-text builders; product Lua is not changed):
- fixed meta = chunk setup + reading the meta hash and gates (~110-140 us every call, regardless of jobs).
- choose = claim: reading each candidate's whole job hash and validating it. finish: reading each item's job hash and planning the finish.
- after-image = deciding and buffering the job writes, index changes, event, plus building the reply text and the receipt text (the two figures in brackets are the reply text and the receipt text alone).
- redis writes = the actual redis.call writes in commit.
- payload reads = claim only: reading job payloads after commit.
- other bookkeeping = the remainder (receipt join, event text, ops build).


### claim script (production lean path). Phases: meta+frame ~100 us fixed; choose = read each candidate job + validate; after-image = buffer job writes/index/event + build reply text + receipt text; writes = the real redis.call writes + wake; payload reads = read job payloads after commit

| storage | jobs/call | script total us/call (range) | us/job | fixed meta | choose | after-image (of which reply text / receipt text) | other bookkeeping | redis writes | payload reads | Redis evalsha us/call |
|---|---|---|---|---|---|---|---|---|---|---|
| AOF always on disk | 1 | 584 (573-648) | 584 | 138 | 166 | 94 (25 / 20) | 42 | 120 | 24 | 828 (721-1188) |
| AOF always on disk | 8 | 1448 (1302-1477) | 181 | 140 | 406 | 444 (122 / 97) | 108 | 300 | 50 | 1704 (1569-1802) |
| AOF always on disk | 32 | 4390 (4377-4705) | 137 | 139 | 1258 | 1653 (484 / 418) | 409 | 755 | 176 | 6411 (4849-6707) |
| AOF always on tmpfs | 1 | 564 (489-610) | 564 | 111 | 144 | 99 (22 / 19) | 67 | 112 | 31 | 1146 (690-1725) |
| AOF always on tmpfs | 8 | 1426 (1330-1694) | 178 | 132 | 473 | 391 (118 / 106) | 82 | 304 | 44 | 2073 (1665-7304) |
| AOF always on tmpfs | 32 | 4358 (4088-4418) | 136 | 136 | 1322 | 1558 (431 / 384) | 350 | 761 | 231 | 4619 (4180-4929) |

### finish script (production lean path). Phases: meta+frame ~100 us fixed; choose = read job hash per item (plans); after-image = compute writes + reply text + receipt text; writes = real redis.call writes; payload reads ~0

| storage | jobs/call | script total us/call (range) | us/job | fixed meta | choose | after-image (of which reply text / receipt text) | other bookkeeping | redis writes | payload reads | Redis evalsha us/call |
|---|---|---|---|---|---|---|---|---|---|---|
| AOF always on disk | 1 | 534 (480-538) | 534 | 122 | 114 | 80 (8 / 9) | 36 | 173 | 9 | 693 (690-714) |
| AOF always on disk | 8 | 1290 (1248-1312) | 161 | 120 | 417 | 346 (46 / 48) | 78 | 319 | 10 | 1558 (1535-1559) |
| AOF always on disk | 32 | 4034 (3864-4206) | 126 | 122 | 1490 | 1358 (181 / 176) | 231 | 823 | 10 | 4744 (4262-5481) |
| AOF always on tmpfs | 1 | 502 (479-606) | 502 | 120 | 95 | 84 (8 / 9) | 33 | 162 | 8 | 702 (603-1426) |
| AOF always on tmpfs | 8 | 1359 (1358-1763) | 170 | 121 | 419 | 414 (48 / 50) | 70 | 325 | 10 | 1692 (1639-2977) |
| AOF always on tmpfs | 32 | 4277 (4028-4337) | 134 | 115 | 1551 | 1360 (191 / 190) | 282 | 960 | 9 | 5182 (4299-5426) |
(Disk and tmpfs in-script numbers are equal within noise, as expected: fsync wait is outside the script. The main-thread CPU per job figure the tool prints was noisy at k=1 (1.6-3.4 ms/job) and is not used.)

Also run: the generic (non-lean) frame with its own phase marks, `profile_worker.py` default mode, 3 runs each (gen-*.txt). It is not the production path; claim k=8 there was 1930 us total, of which decide (choose + reserve + begin per job) was ~1060 us, reply_encode ~8 us.

## Commands
- docker run -d --name r2prof-disk -p 127.0.0.1:57411:6379 redis:8.2-alpine redis-server --appendonly yes --appendfsync always --save ""
- docker run -d --name r2prof-tmpfs --tmpfs /data -p 127.0.0.1:57412:6379 redis:8.2-alpine redis-server --appendonly yes --appendfsync always --save ""
- cd eng/bench-compare/redis-group; python3 profile_worker.py --port {57411|57412} --lua scratchpad/r2prof/lua --k 1,8,32 --calls 40 --lean-marks   (3 rounds each; driver scratchpad/r2prof/run.sh, aggregation agg2.py)
- same without --lua/--lean-marks for the generic-frame phase run.

## Bottom line
The historical profile (371 us building replies vs 229 us choosing jobs for an 8-job claim) is not confirmed. Today an 8-job claim costs about 1.45 ms in-script; choosing (reading and validating job hashes) is about 410-470 us, the whole after-image step is about 390-440 us, and the reply text itself is only about 120 us (receipt text another ~100 us), so building the reply is neither the biggest cost nor close to 371 us. The biggest single pieces are choosing the jobs, buffering the writes (the after-image) and the real Redis writes (~300 us); a smaller reply could save at most the ~120 us reply-text slice (about 8%) plus some payload/network bytes, so R2 is worth little on CPU, and the fixed ~130 us per call favors larger batches more than a smaller reply does. Finish at 8 jobs (1.3-1.4 ms) has the same shape: reading job hashes ~420 us, after-image ~350-410 us of which reply text is only ~48 us.
