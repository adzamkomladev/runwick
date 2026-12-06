# Client CPU profile, PostgreSQL add and bulk path (HEAD a5706a3, Release)

Host: shared 8-core VM, load 2 to 8 during runs (mostly our own bench plus bench-pg backends), bench-pg through 127.0.0.1:55499 (connect only). NOT the reference host: read shares. 1 KiB payload. Per-run `uptime` lines are in each `<run>-<kind>/uptime.txt`.
Runs: c1 = `bench --mode enqueue --workers 16 --calls 1`; c16 = same with `--calls 16`; bulk = `--mode bulk --calls 1 --batch-items 1000` (ci/run.py args). Each run was repeated per tool (plain, counters, trace, alloc, wire, perf), n = 6,000 / 40,000 / 100,000 (perf: 8,000 / 50,000 / 150,000). Tools run alone, one at a time.

Method notes
- Per-add CPU and GC come from dotnet-counters over the steady seconds of the window (first 3 s and last 1 s skipped): `*-counters/summary.txt`.
- CPU categories come from `perf record -F 999 -g` on the bench process (DOTNET_PerfMapEnabled=3, ReadyToRun=0, W^X off so managed frames resolve), 8 s window starting 6 s after timed-start: `*-perf/pc.txt`. perf plus R2R off inflates CPU about 15-25% over the counters figure; read shares. libcoreclr.so has no symbols, so GC and allocation slow path show as "libcoreclr native leaf" (cross-cut row), not split further.
- dotnet-trace sampled-thread-time was also collected (`*-trace/summary.txt`) but its 1 ms thread suspension distorts it (PollGC and RunFinalizers dominate, 22-50% of "CPU"); not used for the tables.
- Allocation: GC AllocationTick (keyword 0x1, verbose), parsed with a scratch TraceEvent tool (`ta/`); tick shares scaled to counters bytes per add (`*-alloc/summary.txt`).
- Wire: tcpdump on lo, port 55499, timed window only (`*-wire/wire.txt`).

## Headline per add (steady, counters)

| | c1 | c16 | bulk (per job) |
|---|---:|---:|---:|
| adds or jobs per s | 304 | 2,038 | 5,420 |
| client process CPU us per add (user + system) | 1,374 (1,005 + 369) | 585 (443 + 142) | 112 (99 + 13) |
| cores busy | 0.42 | 1.19 | 0.61 |
| allocated bytes per add | 73,755 | 69,726 | 46,747 |
| GCs per 1,000 adds (gen0 / gen1 / gen2) | 17.8 / 0 / 0.2 | 0 / 11.3 / 0 | 5.1 / 1.9 / 0.9 |
| GC pause, share of wall; us per add | 0.5%; 16.6 | 5.6%; 27.5 | 16.2%; 29.9 |
| thread pool work items per add; queue length | 1.13; 0 | 0.51; 0 (max 1) | 0.01; 0 |
| lock contentions per add | 0 | 0.001 | 0 |
| bytes to PostgreSQL per add or job | 1,943 | 1,939 | 1,483 |
| bytes back from PostgreSQL | 300 | 296 | 132 |
| packets to PG per add | 1.04 | 1.01 | 0.17 |

Earlier profile (before row 9 and other fixes): about 2,725 us per add at c1. Now 1,374 (steady) / 1,600 (whole window including warm-up). GC pause measured is 17-30 us per add, so the earlier "GC suspension 654 us" was mostly sampler artefact (PollGC); the real GC cost is the allocation work, visible as libcoreclr time below.

## CPU us per add by category (perf, shares are the reliable part)

| Category | c1 | c16 | bulk |
|---|---:|---:|---:|
| Total (perf, ex JIT thread) | 1,918 | 727 | 100 |
| Thread pool dispatch, wake-ups, spin, locks (callers in TP/Task frames; mostly kernel futex/sched and syscalls) | 772 | 210 | 12 |
| Npgsql read and socket (incl. kernel send/recv/epoll) | 420 | 175 | 9 |
| SHA-256 plus canonical encode plus fingerprints (CanonicalEncoder, Fingerprints, libcrypto) | 148 | 83 | 20 |
| Guid and misc BCL (Guid.CreateVersion7, strings, Linq) | 121 | 55 | 12 |
| Npgsql parameter binding and write | 83 | 38 | 2 |
| Runwick PgStore / PgRunner / PgRow | 79 | 46 | 2 |
| Runwick dispatcher / grouper / JobDispatcher | 55 | 23 | 4 |
| Npgsql other (command exec, pool) | 40 | 18 | 0 |
| System.Text.Json (JsonNode builds in PgStore: policy, headers) | 37 | 16 | 3 |
| Envelope building (PreparedEnvelopeCodec, DispatchPreparer) | 24 | 16 | 7 |
| Npgsql SQL parse (SqlQueryParser.ParseRawQuery) | 24 | 15 | 0 |
| Payload serializer and scanner (RunwickJsonProfile, JsonPayloadScanner) | 23 | 15 | 12 |
| base64 | n/a (below 1) | n/a | 2 |
| Other managed and native-only (GC background thread in bulk: 12) | 92 | 17 | 15 |
| JIT warm-up (excluded above) | 32 | 7 | 12 |
| Cross-cut: libcoreclr native leaf (GC, allocation slow path, stubs), inside the rows above | 297 | 103 | 43 |
| Cross-cut: kernel scheduler/futex leaf, inside the rows above | 343 | 100 | 6 |

Reading: at c1 the add is latency bound and the process burns CPU waking and parking pool threads (two or three async hops per add, each a futex wake and a context switch): about 40% of client CPU. At c16 that falls to 29% and read/socket plus serialization take over. In bulk the cost is allocation and GC: libcoreclr (43 of 100 us per job) plus the GC pause share of 16%; Runwick's own envelope, canonical encoding and hashing sit on top of 47 KB per job.

## Top 25 exclusive frames (perf, us per add)

Files: `c1-perf/pc.txt`, `c16-perf/pc.txt`, `bulk-perf/pc.txt` (each lists 25 frames and 30 inclusive Runwick/Npgsql frames). Condensed, c1 / c16 / bulk:
- libcoreclr.so (no symbols): 297 / 103 / 43
- libclrjit.so: 12 / 3 / 8
- kernel: x86_pmu_enable_event 57 (perf overhead), update_curr 39, pick_next_task_fair 30, __pv_queued_spin_lock_slowpath 28, _raw_spin_lock 19, __schedule 18 (c1); similar at c16 at a third of the size
- libc: pthread_mutex_lock 20 / unlock 16, __tls_get_addr 23 (c1)
- Npgsql.NpgsqlParameterCollection.ProcessParameters 21 / 9 / 0.2
- Npgsql.SqlQueryParser.ParseRawQuery 17 / 11 / 0
- libcrypto 16 / 8 / 2
- CoreLib LowLevelLifoSemaphore.WaitForSignal 12, ThreadPoolWorkQueue.Dispatch 12 (c1)
- Memmove 0.8-7, Utf8Utility.TranscodeToUtf8 0.5-0.6, PgRow.Read 0.5, DispatchGrouper.LeadAsync 0.4, CanonicalEncoder.Write 0.4-4
- bulk: EnvelopeWriter.Quote 1.9, JsonPayloadScanner.ReadString 1.7, CanonicalEncoder.Utf8 0.6, Convert.TryToBase64Chars 0.4, PgArrayConverter.Write 0.6

Inclusive (c1, us per add): PgRunner.InvokeAsync 815, Npgsql ExecuteReader 835 (includes the wait-side reads), DispatchPreparer.Prepare 265, Npgsql WriteExecute 138, WriteBuffer.Flush 109, PrepareItem 86, CanonicalEncoder.Write 74, EncodeForDigest 53, DigestStreaming 42, RunwickJsonProfile.Serialize 40, ProcessParameters 39, ProcessRawQuery 39, PgRow.Read 36, ParseRawQuery 32, MapDispatch 27, EvpMdCtxCreate 24.

## Allocation per add (B/add; ticks scaled to counters; from `*-alloc/summary.txt`)

c1 (73.8 KB total), top by type: byte[] 18.4 K, string 16.9 K, NpgsqlParameter 6.9 K, char[] 3.0 K, KeyValuePair[] (canonical) 2.1 K, ValueTuple[] (canonical sort) 1.9 K, NpgsqlParameter[] 1.4 K, JsonNode Entry[] 1.4 K, Linq OrderedIterator 1.3 K + 1.0 K.

Top 15 type/stack, c1:
1. byte[] 4,017 RunwickJsonProfile.Serialize (BoundedBufferWriter) from DispatchPreparer.PrepareItem (plus 1,255 for the buffer ctor)
2. NpgsqlParameter 3,409 PgRunner.InvokeAsync (AddWithValue x15)
3. NpgsqlParameter 2,655 PgCall.Bind (new NpgsqlParameter per param, per attempt)
4. byte[] 2,152 BufferedStream shadow buffer in CanonicalEncoder.DigestStreaming
5. char[] 2,079 StringBuilder in JsonPayloadScanner.ReadString (plus string 1,399 from its ToString)
6. string 1,973 string.Concat in PgRunner.InvokeAsync (SQL text)
7. string 1,830 + 1,507 SqlQueryParser.ParseRawQuery (rewritten SQL and StringBuilder)
8. byte[] 1,651 MemoryStream growth in CanonicalEncoder.Write
9. string 1,580 harness: LoadJob padding string (not product)
10. string 1,509 + 1,472 string.Join in PgRunner.InvokeAsync (parameter list text)
11. byte[] 1,506 CanonicalEncoder.Utf8 per string
12. plus Linq OrderBy sort of canonical members (OrderedIterator, EnumerableSorter, Comparison, int[]: about 4 K together)
13. JsonObject/Entry[] 1,492 x2: PgStore.MapDispatch and PgStore.PolicyJson
14. Entry<string,int>[] 1,492 NpgsqlParameterCollection.IndexOf lookup built in ParseRawQuery
15. ValueTuple`3[] 1,919 List in PgStore.DispatchOneCall

c16: same shape (69.7 KB; NpgsqlParameter 106 MB of 1.1 GB ticks = 9.6%, byte[] 23.6%, string 19.2%).
bulk (46.7 KB per job): byte[] 17.2 K (RunwickJsonProfile.Serialize 5.4 K, MemoryStream growth in canonical encoding 2.9 K + 1.3 K, PreparedEnvelopeCodec.EnvelopeWriter.ToArray 2.5 K, Fingerprints.ForBatch MemoryStream.ToArray 1.5 K, Utf8 1.2 K), char[] 7.7 K (StringBuilder in JsonPayloadScanner.ReadString 2.3 K, EnvelopeWriter.Base64 1.6 K, EnvelopeWriter.Quote 1.3 K + 0.7 K), string 6.0 K (harness padding 2.2 K, scanner 2.0 K), StringBuilder 1.3 K, KeyValuePair[] 1.6 K (Fingerprints.Business).

## Wire size and the 922 B per-job overhead

Single add: 1,943 B to PostgreSQL in one packet, three Bind/Execute pairs plus one Sync (set_config timeouts, plan guard/dispatch_one_v1) and no separate COMMIT packet. Payload is 1,013 B, so 930 B is overhead (the 922 B figure). From the largest Bind (1,835 B, 31 parameters):
- capabilities JSON (p_capabilities): 162 B, identical on every call
- two retry-policy JSONs (p_retry, p_unstarted): 109 + 109 = 218 B, identical for every job with the default policy
- per-parameter length prefix: 31 x 4 = 124 B
- fingerprint 32 B, p_revisions array 32 B, headers JSON `{"business":{},"diagnostic":{}}` 32 B, command id, job id, store id 16 B each, names ("wl.load", "runwick.json", "load", "medium", "Dispatch", "bench", "durable") about 50 B, small ints and flags
- Bind framing and the other two Bind messages: about 70 B
Bulk (1,483 B per job): per-job arrays carry the payload (1,013), two retry-policy copies of about 102 B each (p_retry, p_unstarted arrays, 102,285 B per 1,000 jobs each), the headers array 32 B, name arrays (wl.load 11 B, runwick.json 16 B, load 8 B, medium 10 B), and per-element 4 B prefixes; the per-call constants (capabilities) are amortised. The 4 B element prefix times about 14 arrays is about 56 B per job.

## Largest removable client costs (with src pointers)

1. Thread wake-ups and context switches at low concurrency: 770 us of 1,918 per add at c1 (40%), 210 at c16. Cause: a chain of async hops per add (DispatchGrouper.LeadAsync src/Runwick/Dispatch/DispatchGrouper.cs, PgRunner.InvokeAsync/CallOnceAsync/WithRetriesCoreAsync src/Runwick.Postgres/Store/PgRunner.cs:542 ff, Npgsql read continuation). Fewer awaits or running the continuation inline (no hop through the pool when the reply is already there) would remove most; this is also the c1 critical path.
2. Per-call SQL and parameter work Npgsql repeats every call: ParseRawQuery 24 + ProcessParameters about 25 + string Concat/Join of the SQL text and parameter list (about 5 KB per add) + 15 AddWithValue and new NpgsqlParameter per attempt, about 140-180 us at c1 and 6 KB of NpgsqlParameter garbage. Pointers: PgRunner.cs:567-585 (string.Join(...) builds the call text each time), PgCall.cs:28-34 (Bind allocates a new parameter per value), PgStore.Dispatch.cs:115-128 (DispatchOneCall). Cache the SQL text per function and use positional parameters (NpgsqlBatchCommand with a prepared statement or a reusable text) to skip ParseRawQuery.
3. Canonical encoding plus fingerprint plus SHA-256: 148 us at c1, 83 at c16, 20 per job in bulk, and about 15 KB per add of garbage (BufferedStream shadow buffer, MemoryStream growth, Utf8 per string, LINQ OrderBy over members). Pointers: src/Runwick/Serialization/CanonicalValue.cs:96 (EncodeForDigest), :107 (DigestStreaming with BufferedStream(CryptoStream)), :130 (Write), :165 (OrderBy per object), :189 (Utf8); Fingerprints.cs:99 (ForDispatch), :120 (ForBatch); the policy digest is recomputed per item in the single path (Fingerprints.cs:38 Policy, :48 Retry) while ForBatch already caches it per policy object. Pre-sort members once, use pooled buffers, SHA256.HashData on a span, cache policy digests.
4. JsonPayloadScanner.ReadString builds a StringBuilder and string for every property name and value: 2.1 K char[] plus 1.4 K string per add at c1, 4.3 K per job in bulk (src/Runwick/Serialization/JsonPayloadScanner.cs:331-340, :160). Read spans, only materialise names. RunwickJsonProfile.Serialize allocates a bounded buffer each call (RunwickJsonProfile.cs:70, :286; 5.3 K per add): pool it.
5. JSON documents rebuilt per add that are constant: p_retry/p_unstarted (PgStore.Dispatch.cs:126-127, PolicyJson PgStore.cs:247, 3 K for JsonObject plus 218 wire bytes) and headers (PgStore.Dispatch.cs:270-287, `{"business":{},"diagnostic":{}}`): cache the string per policy object / empty headers constant. Capabilities JSON (162 B) is cached as a string but is still sent and parsed by the server on every call (PgRunner.cs:577, :311): send it once per connection or let the server skip when unchanged.
6. Bulk path (envelope export): EnvelopeWriter Quote/Base64/ToArray (PreparedEnvelopeCodec.cs:282-356) plus Fingerprints.ForBatch MemoryStream.ToArray allocate about 9 KB per job of char[]/byte[]; write base64 and quoted strings straight into the output span. libcoreclr (GC) is 43 of 100 us per job and GC pause is 16% of wall.
7. Per-parameter wire overhead: constant parameters (capabilities 162 B, retry policies 218 B, store id, class, deadline cap, epoch) could be defaults on the server function: about 400 B of the 930 B overhead per add.

Not product: bench harness LoadJob.Create allocates a 1 KiB padding string per add (1.6 K per add at c1, 2.2 K per job in bulk).
