#!/usr/bin/env python3
"""summ.py counters|wire RUN... : steady per-add figures."""
import sys, json, csv, time, re, collections, os
S = os.path.dirname(os.path.abspath(__file__))
N = {"c1": 4000, "c16": 24000, "bulk": 80000, "drain16": 12000}   # adds or jobs in the timed window (bulk: jobs, 100 per call)
def meta(run): return json.load(open(f"{S}/runs/{run}/meta.json"))
def window(run):
    p = meta(run)["phases"]; return p["timed-start"]/1000, p["timed-end"]/1000
def counters(kind):
    run = f"{kind}-counters"; ts, te = window(run); n = N[kind]; rate = n/(te-ts)
    tz = time.mktime(time.localtime(ts)) - time.mktime(time.gmtime(ts))  # local = utc + tz... use localtime strings
    rows = collections.defaultdict(dict)
    for r in csv.DictReader(open(f"{S}/runs/{run}/counters.csv")):
        t = time.mktime(time.strptime(r["Timestamp"], "%m/%d/%Y %H:%M:%S"))
        rows[t][r["Counter Name"]] = float(r["Mean/Increment"])
    lo, hi = ts+3, te-1
    sel = [v for t, v in sorted(rows.items()) if lo <= t <= hi]
    def tot(prefix):
        return sum(sum(x for k, x in v.items() if k.startswith(prefix)) for v in sel)
    def tot_exact(sub):
        return sum(sum(x for k, x in v.items() if sub in k) for v in sel)
    secs = len(sel); adds = rate*secs
    u = tot_exact("cpu.mode=user"); s = tot_exact("cpu.mode=system")
    out = {"kind": kind, "adds_per_s": round(rate,1), "steady_seconds": secs, "window_s": round(te-ts,1),
      "cpu_us_user": round(u*1e6/adds,1), "cpu_us_system": round(s*1e6/adds,1), "cpu_us_total": round((u+s)*1e6/adds,1), "cores_busy": round((u+s)/secs,2),
      "alloc_bytes_per_add": round(tot_exact("heap.total_allocated")/adds),
      "gc_gen0_per_1000": round(tot_exact("heap.generation=gen0]")*1000/adds,1) if False else None}
    for g in ("gen0","gen1","gen2"): out[f"gc_{g}_per_1000"] = round(sum(x for v in sel for k,x in v.items() if k.startswith("dotnet.gc.collections") and g in k)*1000/adds,2)
    pause = tot_exact("gc.pause.time"); out["gc_pause_share_pct"] = round(pause/secs*100,2); out["gc_pause_us_per_add"] = round(pause*1e6/adds,1)
    out["tp_items_per_add"] = round(tot_exact("thread_pool.work_item.count")/adds,2)
    q = [x for v in sel for k,x in v.items() if "thread_pool.queue.length" in k]; out["tp_queue_max"] = max(q) if q else None
    out["lock_contentions_per_add"] = round(tot_exact("lock_contentions")/adds,4)
    out["tp_threads_max"] = max((x for v in sel for k,x in v.items() if "thread_pool.thread.count" in k), default=None)
    return out
def wire(kind):
    run = f"{kind}-wire"; ts, te = window(run); n = N[kind]
    to = fr = pto = pfr = pall = 0
    for l in open(f"{S}/runs/{run}/lo.txt"):
        m = re.match(r"(\d+\.\d+) IP \S+\.(\d+) > \S+\.(\d+): .*length (\d+)", l)
        if not m: continue
        t = float(m.group(1))
        if not (ts <= t <= te): continue
        ln = int(m.group(4))
        if m.group(3) == "56392": to += ln; pto += ln > 0
        elif m.group(2) == "56392": fr += ln; pfr += ln > 0
    return {"kind": kind, "bytes_to_redis_per_add": round(to/n,1), "bytes_from_redis_per_add": round(fr/n,1), "data_packets_to_per_add": round(pto/n,2), "data_packets_from_per_add": round(pfr/n,2)}
if __name__ == "__main__":
    fn = counters if sys.argv[1] == "counters" else wire
    for k in sys.argv[2:]: print(json.dumps(fn(k)))
