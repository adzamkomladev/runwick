#!/usr/bin/env python3
"""Stage 5 summaries from artifacts/stage5/{pg,redis,sqlite}: median jobs/s per fixture and arm with the control ratio, plus per-store attribution.
Writes summary.json next to this file and prints markdown tables. Raw ledgers and database files stay out of the repo."""
import collections, glob, json, os, statistics as st, sys
A = sys.argv[1] if len(sys.argv) > 1 else "/root/work/Spindle-s4review/artifacts/stage5"
FX = ["control", "f1", "f2", "f3", "f4"]; ARMS = [("default", 16), ("default", 64), ("fast", 16), ("fast", 64)]
def runs(store):
    out = collections.defaultdict(list)
    for f in sorted(glob.glob(f"{A}/{store}/*-raw.json")):
        r = json.load(open(f)); d = r.get("drain") or {}
        if d.get("finished") and d.get("completionsPerSec") is not None: r["_f"] = f; out[r["arm"] if "arm" in r else os.path.basename(f)].append(r)
    return out
summary = {}
for store in ("pg", "redis", "sqlite"):
    g = runs(store); tab = {}
    for fx in FX:
        for prof, sl in ARMS:
            key = f"{fx}-{prof}-{sl}"; rs = [r for a, v in g.items() for r in v if a.rsplit("-r", 1)[0] == key] if store == "pg" else g.get(key, [])
            if not rs: continue
            j = [r["drain"]["completionsPerSec"] for r in rs]
            row = {"rounds": len(rs), "jobsPerSecMedian": round(st.median(j)), "min": round(min(j)), "max": round(max(j)), "finishedAll": all(r["drain"]["finished"] >= (100000 if fx in ("f3", "f4") else 20000) - (200 if fx == "f4" else 0) for r in rs)}
            if store == "pg":
                row["walBytesPerJob"] = round(st.median(r["delta"]["wal"]["wal_bytes"] / r["drain"]["finished"] for r in rs))
                row["duplicateHandlerStarts"] = sum((r.get("ledger") or {}).get("duplicateHandlerStarts") or 0 for r in rs)
            if store == "redis":
                row["redisCpuMsPerJob"] = round(st.median(1000 * sum(r["delta"]["cpuSeconds"].values()) / r["drain"]["finished"] for r in rs), 2)
                row["scriptUsecPerJob"] = round(st.median(sum(v["usec"] for k, v in r["delta"]["commands"].items() if k in ("evalsha", "eval", "fcall")) / r["drain"]["finished"] for r in rs))
            if store == "sqlite":
                row["writerStatementsPerJob"] = round(st.median(r["drain"]["sqlite"]["writerStatements"] / r["drain"]["finished"] for r in rs), 2)
            tab[key] = row
    summary[store] = tab
json.dump(summary, open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "summary.json"), "w"), indent=1)
for store, tab in summary.items():
    print(f"\n### {store}\n\n| fixture | " + " | ".join(f"{p} {s}" for p, s in ARMS) + " |\n|---|" + "---:|" * len(ARMS))
    for fx in FX:
        cells = []
        for prof, sl in ARMS:
            r = tab.get(f"{fx}-{prof}-{sl}"); c = tab.get(f"control-{prof}-{sl}")
            cells.append("n/a" if not r else f"{r['jobsPerSecMedian']:,} ({r['jobsPerSecMedian'] / c['jobsPerSecMedian']:.2f}×)" if c and fx != "control" else f"{r['jobsPerSecMedian']:,}")
        print(f"| {fx} | " + " | ".join(cells) + " |")
