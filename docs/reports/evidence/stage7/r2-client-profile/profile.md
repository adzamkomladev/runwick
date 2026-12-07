# Client CPU profile, Redis add, bulk and drain path (HEAD 1e7e5841, Release)

Host: shared 8-core VM, load 2 to 22 during runs (other sessions' work; per-run `uptime` before/after in `uptime.txt`), bench-redis through 127.0.0.1:56392 (Redis 8.2.11, appendfsync always, unchanged config). NOT the reference host: read shares. 1 KiB payload. Same method as `../p1d-profile/profile.md`, same bench (`Runwick.Workloads bench --store redis`, flags below), store Redis, plain `RedisOptions` (no grouping, no `--redis-functions`, so scripts go by EVALSHA).
Runs: c1 = `--mode enqueue --workers 16 --calls 1` (n 4,000 after 300 warm-up adds); c16 = same with `--calls 16` (n 24,000); bulk = `--mode bulk --calls 1 --batch-items 100` (n 80,000 jobs, 800 calls). Redis caps a bulk call at 100 items (PostgreSQL 1,000), so "bulk" here is 100 per call and figures are per job. drain16 = `--mode drain --workers 16 --calls 1` (n 12,000 jobs seeded first, then claim + run no-op handler + finish; per job). Each run was repeated per tool (counters, trace, wire, perf), one at a time. Before every run: server-side `FLUSHALL` and `DBSIZE` 0, bench started with `--redis-reuse` so the client flushes nothing. `tools/` has the scripts (drive.py, summ.py, pc.py, al.py, pcap.py, TraceEvent parser).

Method notes
- Per-add CPU and GC come from dotnet-counters (System.Runtime, 1 s) over the steady seconds of the window (first 3 s and last 1 s skipped): `*-counters-summary.txt`. Adds per second = n / window.
- CPU categories come from `perf record -F 999 -g` on the bench process (DOTNET_PerfMapEnabled=3, ReadyToRun=0, W^X off), an 8 s window starting 4 s after timed-start: `*-perf-pc.txt`. A sample is put in the category of the first frame (leaf towards root) that matches a rule, so a kernel futex leaf under a Redis frame counts as Redis and a bare `sched_yield` counts as thread pool. perf plus R2R off inflates CPU over the counters figure (c1 2,211 vs 1,498; c16 652 vs 449; drain 1,321 vs 1,280; bulk 74 vs 86): read shares. libcoreclr has no symbols, so GC and allocation slow path show as the cross-cut row only.
- Allocation: GC AllocationTick (keyword 0x1, verbose, ReadyToRun off), parsed with a scratch TraceEvent tool (`tools/ta-Program.cs`); tick shares scaled to counters bytes per add (`*-alloc-summary.txt`). Only the first Runwick / StackExchange / System.Text.Json frames of each stack are kept.
- Wire: tcpdump on lo, port 56392, timed window only (`*-wire.txt`). One full-capture of 5 adds gave the argument sizes of a single EVALSHA (`single-add-evalsha-args.txt`).
- Loads during runs: c1 counters 5.6 to 5.0, c16 trace 9 to 22, perf runs 10 to 18. The perf and trace runs were hit hardest; the counters runs (the headline) ran at load 4 to 6.

## Headline per add or job (steady, counters)

| | c1 | c16 | bulk (per job, 100 per call) | drain16 (per job, claim + finish) |
|---|---:|---:|---:|---:|
| adds or jobs per s | 202 | 1,483 | 4,399 | 670 |
| client process CPU us per add (user + system) | 1,498 (963 + 535) | 449 (312 + 137) | 86 (70 + 16) | 1,280 (911 + 370) |
| cores busy | 0.30 | 0.67 | 0.38 | 0.86 |
| allocated bytes per add | 26,291 | 26,629 | 19,683 | 53,944 |
| GCs per 1,000 adds (gen0 / gen1 / gen2) | 6.5 / 0 / 0.31 | 3.8 / 1.9 / 0 | 0 / 3.1 / 0 | 7.4 / 3.5 / 0.11 |
| GC pause, share of wall; us per add | 0.19%; 9.5 | 1.2%; 8.3 | 3.8%; 8.6 | 1.7%; 26.0 |
| thread pool work items per add; queue length | 3.0; 0 (max 1) | 1.6; 0 | 0.03; 0 (max 1) | 7.9; 0 (max 1) |
| lock contentions per add | 0.023 | 0.0045 | 0.0012 | 0.014 |
| bytes to Redis per add or job | 1,958 | 1,959 | 1,438 | 865 |
| bytes back from Redis | 213 | 215 | 119 | 2,912 |
| data packets to Redis per add; back | 1.00; 1.00 | 0.77; 0.16 | 0.04; 0.01 | 0.40; 0.33 |

Against PostgreSQL (p1d): Redis c1 CPU is about the same (1,498 vs 1,374 us) but allocation is a third (26 vs 74 KB); c16 449 vs 585 us; bulk 86 vs 112 us per job (100 vs 1,000 per call). At c1 the process is 0.30 core busy for a 5 ms add: latency bound (appendfsync always).

## CPU us per add by category (perf, shares are the reliable part)

| Category | c1 | c16 | bulk | drain16 |
|---|---:|---:|---:|---:|
| Total (perf, ex JIT thread) | 2,211 | 652 | 74 | 1,321 |
| Thread pool dispatch, wake-ups, spin, locks (of which `sched_yield` spin in LowLevelLifoSemaphore: 448 / 118 / 7 / 192; futex wake/wait: 280 / 73 / 8 / 172) | 1,213 | 292 | 23 | 681 |
| StackExchange.Redis socket, read, write (incl. kernel send/recv/epoll) | 399 | 108 | 8 | 149 |
| Canonical encode + SHA-256 + fingerprints (CanonicalEncoder, Fingerprints, libcrypto) | 133 | 57 | 16 | 45 |
| System.Text.Json (JsonNode builds and parses: policy, headers, reply) | 83 | 31 | 5 | 99 |
| StackExchange.Redis other (message build, ScriptEvaluate, result processing) | 69 | 41 | 5 | 35 |
| Envelope building (DispatchPreparer, PreparedEnvelopeCodec) | 64 | 28 | 7 | n/a |
| Argument building (RedisStore.AddItemArgs, Headers, Frame, KnownCapabilities) | 54 | 20 | 0.4 | 16 |
| Runwick other (RedisStore, RxClient, RxRunner plumbing) | 51 | 28 | 3 | 52 |
| Reply parsing (RxReply.Parse, ReceiptCodec, RedisResult) | 48 | 15 | 2 | 35 |
| Worker engine (claim loop, lease, finish: Runwick.Worker) | n/a | n/a | n/a | 172 |
| Dispatcher / JobDispatcher (grouper not used: GroupDispatches off) | 34 | 17 | 2 | n/a |
| Guid, strings, BCL and other managed / native-only | 27 | 5 | 1 | 13 |
| Payload serializer and scanner (RunwickJsonProfile, JsonPayloadScanner) | 6 | 3 | 0.4 | 0.2 |
| Other | 14 | 1 | 0.4 | 13 |
| Harness only, not product (Runwick.Workloads LoadJob etc.) | 16 | 4 | 1 | 11 |
| JIT warm-up (excluded above) | 19 | 2 | 1 | 31 |
| Cross-cut: libcoreclr native leaf (GC, allocation slow path, stubs), inside the rows above | 361 | 106 | 17 | 236 |
| Cross-cut: kernel scheduler/futex leaf, inside the rows above | 358 | 76 | 5 | 170 |

Reading: at c1 more than half of the client CPU is the thread pool: with one add in flight the process is mostly waiting, but idle workers spin (448 us per add of `sched_yield` in LowLevelLifoSemaphore.Wait) and every add costs three work items (3.0 per add) and about as many futex wake-ups (280 us). SE.Redis socket work is 18% (399 us) at c1. At c16 the pool share falls to 45% of a much smaller total (292 of 652) because work is already queued when a thread frees up; canonical hashing (57) and JSON (31) are then the largest Runwick-owned rows. In bulk the pool is gone (0.03 items per job) and the cost is Runwick's own: SHA-256 + canonical encoding 16 us of 74, libcoreclr (allocation, GC) 17 us; 19.7 KB per job. In drain the per-job cost is 1,280 us: thread pool 681 (7.9 work items per job), worker engine 172, JSON reply parsing 99, SE.Redis socket 149; allocation 54 KB per job is dominated by reply parsing (strings, byte[] copies, JsonNode).

## Top exclusive frames (perf, us per add)

Files: `*-perf-pc.txt` (each lists 30 exclusive frames and 45 inclusive Runwick / StackExchange frames). Condensed, c1 / c16 / bulk / drain16:
- libcoreclr.so (no symbols): 360 / 105 / 17 / 236
- kernel: x86_pmu_enable_event 77 / 28 / 4 / 47 (perf overhead), update_curr 55 / 11 / 0.5 / 31, __pv_queued_spin_lock_slowpath 46 / 7, pick_next_task_fair 36 / 8 / 20 (drain), __schedule 29 / 6 / 14 (drain), futex_wake 24 / 3
- libc: pthread_mutex_lock 22 / 4 / 0.6 / 19, __tls_get_addr 17 / 8 / 1.2 / 13, [unknown] 23 / 11 / 2.3 / 25
- LowLevelLifoSemaphore.WaitForSignal 22 / 3 (c1 / c16)
- CanonicalEncoder.WriteObject 16 / 4.2 / 1.0, JsonPayloadScanner (CanonicalValue builder) 3.1 / 1.5 (c16 / bulk), Utf16Utility.GetPointerToFirstInvalidChar 12.6 / 5.0 / 1.1 (UTF-8 transcoding of strings), CanonicalEncoder.Utf8Length 0.5, libcrypto 12 / 7 / 3 / 13, SocketAsyncEngine event handler 15.4 (c1)
- OrderedDictionary lookups (JsonObject reads) 0.6 (bulk)

Inclusive (c1, us per add): RxClient.EvalAsync 586, RxRunner.WriteCoreAsync 569, RedisStore.DispatchCallAsync 513, JobDispatcher.SendAsync 463, DispatchPreparer.Prepare 235 (ScanPayload 19, CanonicalEncoder.Write 56, Digest 13, Fingerprints.Business 13, RunwickJsonProfile.Serialize 41), RxRunner.WriteAsync entry 110, SE.Redis RedisBase.ExecuteAsync 64, PhysicalConnection.ReadAllAsync 64, WriteMessageInsideLock 39, Message.WriteTo 34 (ScriptEvaluateMessage.WriteImpl 32), CommitAndParseFrames 44, Message.ComputeResult 32, RedisStore.AddItemArgs 34, RxClient.Frame 29 (KnownCapabilities 27), RxReply.Parse 32, ReceiptCodec.ReadDispatch 32, Headers 12, PolicyJson 7.
Inclusive (drain16, us per job): WorkerEngine.CallAsync 200, ReserveAndBeginAsync 131, CompletionCoordinator.WorkerAsync 112 / NextBatchAsync 105 / SettleBatchAsync 65, FinishAsync 68, FinishManyAsync 61, ReadClaimed 47, RxReply.Parse 40, ReceiptCodec.ReadReserve 27, RedisStore.Draw 17.

## Allocation per add (B/add; ticks scaled to counters; from `*-alloc-summary.txt`)

c1 (26.3 KB total), by type: string 7.7 K, byte[] 3.4 K, RedisValue[] 2.5 K, IListSelectIterator (Fingerprints.Business) 1.1 K, JsonValuePrimitive 1.0 K, JsonNode Entry[] 0.9 K, ReadOnlyArray<KeyValuePair> 0.7 K, KeyValuePair[] 0.6 K, RxReply 0.6 K, List<ScopeRef> 0.5 K, Utf8JsonWriter 0.5 K, OrderedDictionary 0.5 K, int[] 0.5 K, ScriptEvaluateMessage 0.5 K, RedisResult[] 0.5 K.

Top type/stack, c1:
1. string 2,458 `JsonPayloadScanner.ReadValue` / `ReadObject` / `ScanDocument` (string per name and value), plus 0.2 K ReadString
2. string 2,058 harness: `LoadJob.Create` padding string (not product)
3. RedisValue[] 1,372 `RedisStore.DispatchCallAsync` (the final `[.. args]` copy) and 1,029 `AddItemArgs` (the List growth)
4. string 1,314 + 229 `RxClient.KnownCapabilities()` / `Frame` (string.Join of the capability list on every call; the same 143 B sent each time)
5. byte[] 1,256 `JsonDocument.Parse` / `MetadataDb` (parsing the reply JSON: `RxReply.Parse` -> `JsonNode.Parse`)
6. IListSelectIterator 1,143 + KeyValuePair[] 343 `Fingerprints.Business` (LINQ over scopes and members)
7. byte[] 1,142 `DispatchPreparer.Prepare` and 800 `RunwickJsonProfile.Serialize` (+ Utf8JsonWriter 515)
8. JsonValuePrimitive 1,029 + Entry[] 171 `RedisStore.PolicyJson` (two JsonObjects per add for constant retry policies)
9. Entry[] 686 + OrderedDictionary 400 `ReceiptCodec.ReadDispatch` / `JsonObject.InitializeDictionary` (reply JsonObject)
10. RxReply 571, ScriptEvaluateMessage 457, RedisResult[] 457, SingleRedisResult 400 (reply objects; SE.Redis side)
11. ReadOnlyArray<KeyValuePair> 514 `Fingerprints.StringMap`
12. IListSelectIterator 343 + DispatchIntent 343 + List<ScopeRef> 229 `DispatchPreparer.PrepareItem`; Comparison 229 `CanonicalEncoder.WriteObject`; List<ScopeRef> 173 `ScopeRef.Normalize`
13. AsyncStateMachineBox 286 `RxRunner.WriteCoreAsync`, DispatchItem 286

c16: same shape (26.6 KB). bulk (19.7 KB per job): string 5.6 K (JsonPayloadScanner.ReadValue 1.7 K, harness padding 1.5 K + 0.4 K + 0.2 K, RedisValue implicit conversion in RxReply.Parse 0.4 K, AddItemArgs 0.3 K), byte[] 3.1 K (DispatchPreparer.PrepareMany 1.1 K, RunwickJsonProfile.Serialize 1.0 K, CanonicalEncoder.Encode 0.3 K, RxReply.Parse 0.2 K), RedisValue[] 2.2 K (AddItemArgs List growth 1.7 K + 0.3 K), KeyValuePair[] 1.5 K (Fingerprints.Business 0.7 K), Entry[] 0.9 K (PolicyJson 0.45 K), OrderedIterator 0.7 K (ScopeRef.Normalize 0.4 K), Dictionary<string,string> 0.4 K (PrepareItem).
drain16 (53.9 KB per job): string 15.9 K, byte[] 5.9 K, JsonNode Entry[] 5.7 K, JsonValueOfElement 2.4 K, int[] 2.2 K, KeyValuePair[] 1.3 K, JsonObject 1.1 K, SingleRedisResult 1.1 K, ReservedJob 0.8 K. Top stacks: string 3,175 `RedisValue.op_Implicit` in `RxReply.Parse` (each reply cell copied to a string), byte[] 2,189 `ReadRedisValue` (SE.Redis) and 1,893 `RxReply.Parse` (payload copies), strings 1.5 K + 1.2 K + 0.9 K + 0.6 K x 3 System.Text.Json transcoding of `ReceiptCodec.ReadReserve` / `ReadBegin` / `ReadRetry` JsonObjects and the `SmallObjectWithParameterizedConstructorConverter`, byte[] 1,161 `JsonDocument.Parse`, `ResourceMeter.Start/ctor` strings 967 + 698 (Runwick.Worker, per attempt), `JsonNode.ToJsonString` 564 in `FinishManyAsync`.

## Wire size and the per-add overhead (one single add, EVALSHA, 1,955 B)

`single-add-evalsha-args.txt`: one packet, one EVALSHA with 36 arguments, 1,955 B on the wire (counters run: 1,958 per add). Payload is 1,011 B, so 944 B is overhead:
- RESP framing (`*36`, `$len` and CRLF per argument): 239 B
- capabilities string (ARGV 11, `execution=1;concurrency_permits=1;...`): 143 B, the same on every call (KnownCapabilities)
- two retry-policy JSONs (`{"backoff":"exponential","evaluatorVersion":1,...}`): 108 + 108 = 216 B, the same for every job with the default policy
- hex ids: store id 32, command id 32, job id 32 = 96 B; command fingerprint as hex 64 B (32 raw)
- script sha 40 B, meta key `rw:{62656e6368}:meta` 20 B, headers JSON `{"business":{},"diagnostic":{}}` 31 B
- names and small values (op `Dispatch` 8, class `durable` 7, serializer `runwick.json` 12, `wl.load` 7, queue `load` 4, priority `medium` 6, notAfter 13 digits, deadline cap, retention floor, flags): about 100 B
Reply: 213 B back (R status, effect, replayed, code, detail, decided time, result JSON `{"jobId":...,"disposition":...,"match":...,"policyDrift":...}`).
Bulk (1,438 B per job at 100 per call): the per-job values repeat (16 items args each: retry policies 216 B, headers 31 B, names, ids, the 3 x 32 B ids) while the frame (capabilities, store id, command id, fingerprint) is shared by 100 jobs. drain16: 865 B per job to Redis (reserve-and-begin plus finish-many calls) and 2,912 B per job back (the claimed payload 1,011 B, headers, policy, attempt and lease fields; each reply is JSON text inside the RESP array).

## Largest removable client costs (with src pointers)

Numbers are c1 / c16 perf us per add unless stated; counters totals are 1,498 / 449.
1. Thread-pool spin and wake-ups at low concurrency: 1,213 / 292 us per add (55% / 45%); `sched_yield` spin alone 448 / 118; futex 280 / 73; 3.0 / 1.6 work items per add (drain: 681 us, 7.9 items per job). The continuation chain per add is JobDispatcher.SendAsync -> RedisStore.DispatchSingleAsync (src/Runwick.Redis/Store/RedisStore.Ownership.cs:70) -> DispatchCallAsync (:86) -> RxRunner.WriteAsync (src/Runwick.Redis/Store/RxRunner.cs:134, telemetry wrapper Telemetry.MeasureStorage src/Runwick/Telemetry/Telemetry.cs:252) -> WriteCoreAsync (RxRunner.cs:158) -> RxClient.EvalAsync (src/Runwick.Redis/Store/RxClient.cs:470, lane `SemaphoreSlim` gate :474, `DbAsync`) -> SE.Redis completion on the pool. Fewer awaits (take the lane gate and the connection synchronously when free, no async state machine for the telemetry wrapper) removes work items; the spin is the runtime's (`System.Threading.ThreadPool.UnfairSemaphoreSpinLimit` runtime config) and was not tried here: it would show whether the 448 us per add is a product or a runtime-default cost. Drain: the same pattern in Runwick.Worker (CompletionCoordinator, PoolCoordinator, WakeSignal).
2. Canonical encoding + fingerprints + SHA-256: 133 / 57 us, 16 us of 74 per job in bulk, plus about 5 KB per add of garbage (IListSelectIterator and KeyValuePair[] in Fingerprints.Business, ReadOnlyArray in StringMap, Comparison in WriteObject, byte[] in DispatchPreparer.Prepare). Pointers: src/Runwick/Serialization/CanonicalValue.cs:97 (Digest), :107 (Write), :148 (WriteObject), :184 (Utf8Length); src/Runwick/Serialization/Fingerprints.cs:14 and :17 (Business), :39 (Policy), :66 (StringMap), :100 (ForDispatch); src/Runwick/Dispatch/DispatchPreparer.cs:14 (Prepare), :134 (PrepareItem). Presort members once, avoid LINQ and per-call lists, cache the policy digest for a policy object, hash from a pooled span.
3. SE.Redis socket, read, write: 399 / 108 us (18% / 17%), plus 69 / 41 in message build and result processing. One EVALSHA with 36 arguments (RedisValue[] copied twice: `[.. frame, .. args]` at RxClient.cs:437-451 and `[.. args]` at RedisStore.Ownership.cs:~99-101, the `List<RedisValue>` growth in AddItemArgs :138) costs 2.5 KB of RedisValue[] per add. Presize one array of 36 and fill it in place; fewer and shorter arguments (item 6) also shrink SE.Redis's WriteBulkString work (20 us).
4. JSON documents built or parsed per call for constant or tiny content: System.Text.Json 83 / 31 us and about 3 KB per add. Send side: PolicyJson twice per add (src/Runwick.Redis/Store/RedisStore.Ownership.cs:127, :160-161; 1.2 KB, 216 wire bytes, identical for the default policy: cache the string per policy object) and Headers (:197-224; `{"business":{},"diagnostic":{}}` when both maps are empty: constant). Receive side: RxReply.Parse runs `JsonNode.Parse` on the result text (src/Runwick.Redis/Store/RxRunner.cs:62) and ReceiptCodec.ReadDispatch reads it through JsonObject (src/Runwick.Redis/Store/ReceiptCodec.cs:67; 48 / 15 us reply parsing, 1.9 KB). The request side was already made flat (AddItemArgs); return the receipt as flat array cells too. In drain the same costs are bigger (JSON 99 us and 17 KB per job: ReceiptCodec.ReadReserve :124, ReadBegin :183, ReadRetry :163, RxReply row parsing RxRunner.cs:85-98, RxReply.Parse string copies of every cell RxRunner.cs:50-75).
5. `KnownCapabilities()` rebuilt on every call: src/Runwick.Redis/Store/RxClient.cs:464 (LINQ Select, string concat per capability, string.Join; 27 us inclusive at c1, 1.5 KB per add) and the 143 B string sent in ARGV 11 of every call. The list is static for the process (HarnessMarker is a static flag): compute once. Sending it once per connection (or a short hash) would also cut 143 of the 944 overhead wire bytes.
6. Per-call wire constants: capabilities 143 B, retry policies 216 B, store id 32, class, deadline cap and retention floor (RxClient.Frame :437) are the same for every add; defaults held in the script (or one hashed policy id) would save about 400 B of the 944 B overhead and the matching SE.Redis write and server parse time. RESP framing is 239 B and falls with argument count.
7. JsonPayloadScanner materialises strings: 2.5 KB per add and 3 us of exclusive time at c16 (src/Runwick/Serialization/JsonPayloadScanner.cs:106 and :160 call ReadString with capture, :331-342 `Encoding.UTF8.GetString` for every name and value, :361-402 StringBuilder for escaped strings). Only names need strings; values can be spans into the canonical writer. RunwickJsonProfile.Serialize allocates a buffer and Utf8JsonWriter per add (800 B + 515 B).
8. Drain only: ResourceMeter.Start/ctor allocates 1.7 KB of strings per attempt (src/Runwick/Worker/ResourceMeter.cs:49, :35), `JsonNode.ToJsonString` in FinishManyAsync (564 B), and each reply cell becomes a string (RedisValue.op_Implicit, 3.2 KB per job in RxReply.Parse, RxRunner.cs:50). Keep cells as RedisValue / spans where they are only compared.

Not product (harness): LoadJob.Create allocates a 1 KiB padding string per add (2.1 KB per add at c1, 1.5 KB + 0.2 K per job in bulk) and about 16 us of CPU at c1.

Caveats: perf and trace runs are inflated by R2R off, perf sampling and a busy host; the headline counters are the better absolute figures. The `UnfairSemaphoreSpinLimit` idea in item 1 is an untested pointer, not a measurement.
