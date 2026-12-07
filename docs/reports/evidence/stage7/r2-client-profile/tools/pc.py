#!/usr/bin/env python3
"""pc.py KIND : categorise perf samples of KIND-perf into CPU us per add (shares reliable)."""
import sys, subprocess, re, collections, json, os
S = os.path.dirname(os.path.abspath(__file__))
N = {"c1": 4000, "c16": 24000, "bulk": 80000, "drain16": 12000}
kind = sys.argv[1]; run = f"{S}/runs/{kind}-perf"
meta = json.load(open(f"{run}/meta.json")); ph = meta["phases"]; rate = N[kind]/((ph["timed-end"]-ph["timed-start"])/1000)
DUR = 8.0
adds = rate*DUR
txt = subprocess.run(["perf","script","-i",f"{run}/perf.data","-F","comm,tid,ip,sym,dso"], capture_output=True, text=True).stdout
samples = []; cur = None
for line in txt.splitlines():
    if not line.strip():
        if cur: samples.append(cur); cur = None
        continue
    if not line.startswith((" ", "\t")): cur = {"comm": line.split()[0], "fr": []}; continue
    m = re.match(r"\s*([0-9a-f]+)\s+(.*)\s+\((.*)\)\s*$", line)
    if m and cur is not None: cur["fr"].append((m.group(2).strip(), os.path.basename(m.group(3))))
if cur: samples.append(cur)
RULES = [  # (category, regex on symbol); checked per frame leaf to root, first hit wins
 ("Thread pool dispatch, wake-ups, spin, locks", r"sched_yield|LowLevelLifoSemaphore"),
 ("Canonical encode + SHA-256 + fingerprints", r"CanonicalEncoder|CanonicalValue|Fingerprints|EvpMd|SHA256|HashProvider|CryptoStream|DigestStreaming"),
 ("Argument building (RedisStore.AddItemArgs, Headers, frame, ItemJson)", r"RedisStore\.(AddItemArgs|Headers|ItemJson|DispatchCallAsync|InvalidDispatch|PolicyJson|ScopesJson|RatesJson|Op\b|Hex)|RxClient\.(Frame|ReadFrame|Hex|KnownCapabilities|BuildFrame)|RxRunner|KnownCapabilities"),
 ("Reply parsing (ReceiptCodec, RxReply, RedisResult)", r"ReceiptCodec|RxReply|ReadDispatch|RedisResult|ResultProcessor|ParseReply|RxClient\.Read"),
 ("Envelope building (PreparedEnvelopeCodec, DispatchPreparer)", r"PreparedEnvelope|DispatchPreparer|EnvelopeWriter|MapDispatch"),
 ("Payload serializer and scanner (RunwickJsonProfile, JsonPayloadScanner)", r"RunwickJsonProfile|JsonPayloadScanner|BoundedBufferWriter"),
 ("Dispatcher / grouper / JobDispatcher", r"DispatchGrouper|JobDispatcher|Runwick\.Dispatch|Runwick\.Hosting\.|Dispatcher"),
 ("System.Text.Json (JsonNode, ToJsonString)", r"System\.Text\.Json|JsonNode|JsonObject|Utf8JsonWriter"),
 ("StackExchange.Redis socket, read, write (incl. kernel send/recv/epoll)", r"PhysicalConnection|SocketManager|SocketConnection|System\.Net\.Sockets|Pipelines|SocketAsyncEngine|SocketAsyncContext|epoll|sys_(sendto|recvfrom|sendmsg|recvmsg|write|read)\b|sendmsg|recvmsg|tcp_|sock_|inet_|ip_|net_rx|netif|neigh|dev_queue|loopback"),
 ("StackExchange.Redis other (message build, multiplexer, result processing)", r"StackExchange\.Redis|RedisDatabase|ConnectionMultiplexer|\bMessage\b|ScriptEvaluate"),
 ("Harness only, not product (Runwick.Workloads)", r"Runwick\.Workloads"),
 ("Worker engine (claim loop, lease, finish: Runwick.Worker)", r"Runwick\.Worker|WorkerEngine"),
 ("Runwick other (RedisStore, RxClient, Redis store plumbing)", r"Runwick\.Redis|RedisStore|RxClient|RxRunner|StoreCommand|Runwick\."),
 ("Thread pool dispatch, wake-ups, spin, locks", r"ThreadPool|PortableThreadPool|LowLevelLifoSemaphore|WorkerThread|ThreadPoolWorkQueue|futex|WaitForSignal|pthread_cond|Monitor|SpinWait|Task\.|AsyncStateMachine|ExecutionContext|AwaitTaskContinuation|TaskScheduler|Threading"),
]
CAT_RULES = [(c, re.compile(r)) for c, r in RULES]
cat = collections.Counter(); excl = collections.Counter(); incl = collections.Counter(); leafdso = collections.Counter(); total = 0; jit = 0
GC = collections.Counter()
for s in samples:
    fr = s["fr"]
    if not fr: continue
    if "JIT" in s["comm"] or fr[0][1] in ("libclrjit.so",): jit += 1; continue
    total += 1
    excl[(fr[0][0], fr[0][1])] += 1
    leafdso[fr[0][1]] += 1
    seen = set()
    for sym, dso in fr:
        if re.search(r"Runwick|StackExchange", sym) and "AsyncTaskMethodBuilder" not in sym and sym not in seen: seen.add(sym); incl[sym] += 1
    c = None
    for sym, dso in fr:   # leaf first
        for name, rx in CAT_RULES:
            if rx.search(sym): c = name; break
        if c: break
    if c is None:
        c = "Guid, strings, BCL and other managed / native-only" if any(d.endswith("coreclr.so") is False for _, d in fr[:1]) else "Other"
    cat[c] += 1
    if fr[0][1] == "libcoreclr.so": GC["libcoreclr native leaf (GC, allocation slow path, stubs)"] += 1
    if re.search(r"futex|sched|schedule|spin_lock|pick_next|update_curr|ttwu|try_to_wake|switch_to|finish_task|idle", fr[0][0]): GC["kernel scheduler/futex leaf"] += 1
us = lambda n: round(n*1000/999/adds*1000, 1)  # samples/999 s -> us, per add
out = []
out.append(f"run {kind}: samples {len(samples)}, counted {total}, jit-thread {jit}, adds in window {adds:.0f} (rate {rate:.0f}/s x {DUR}s), us per add = samples/999*1e6/adds")
out.append(f"TOTAL_us_per_add {us(total)}  JIT_us_per_add {us(jit)}")
out.append("== categories (us per add; share)")
for c, n in cat.most_common(): out.append(f"{us(n):9.1f}  {100*n/total:5.1f}%  {c}")
out.append("== cross-cut")
for c, n in GC.most_common(): out.append(f"{us(n):9.1f}  {100*n/total:5.1f}%  {c}")
out.append("== top 30 exclusive frames (us per add)")
for (sym, dso), n in excl.most_common(30): out.append(f"{us(n):9.1f}  {sym[:90]}  [{dso}]")
out.append("== top 45 inclusive Runwick/StackExchange frames (us per add)")
for sym, n in incl.most_common(45): out.append(f"{us(n):9.1f}  "+re.sub(r"\[[A-Za-z. ]+\]\s?","",sym)[:120])
open(f"{S}/runs/{kind}-perf/pc.txt","w").write("\n".join(out)+"\n"); print("\n".join(out))
