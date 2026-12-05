#!/usr/bin/env python3
"""Per-call cost budgets from the Stage 7 Phase 0 traced runs. Reads trace-*/r1-*-{a,b}.json, redis-cmds/*, and the Stage 3 a3 PostgreSQL
function profile (single add shape). Prints the tables to stdout; budgets.md was written from this output plus prose.
Measured = read straight from a JSON/commandstats field. Derived = arithmetic on measured fields. Inferred = needs an assumption (marked)."""
import json, re, sys
from pathlib import Path
from statistics import mean

H = Path(__file__).resolve().parent
S3 = H.parent.parent / "stage3/postgres/a3-attribution/functions.json"


def load(store, test):
    return [json.load(open(H / f"trace-{store}/r1-{test}-{r}.json")) for r in "ab"]


def ph(d, name):  # (count, mean ms) of a trace phase, 0 if absent
    t = d["trace"].get(name)
    return (t["count"], t["meanMs"]) if t else (0, 0.0)


def avg(xs):
    return mean(xs)


def rate(d):
    return d.get("insertsPerSec") or d.get("completionsPerSec") or None


def drain_rate(d):  # completions/s from the log field; JSON has it under outcome timing in the summary, so recompute from window
    from datetime import datetime
    f = lambda s: datetime.fromisoformat(s.replace("Z", "+00:00"))
    w = d["window"]
    return d["jobs"] / (f(w["endUtc"]) - f(w["startUtc"])).total_seconds()


def us(ms):
    return round(ms * 1000)


# ---------------------------------------------------------------- PostgreSQL
def pg():
    out = {}
    e = load("postgres", "enqueue-c1")
    wall = avg([1e6 / rate(d) for d in e])
    fn = avg([ph(d, "phase:Dispatch:function")[1] for d in e]) * 1000
    cm = avg([ph(d, "phase:Dispatch:commit")[1] for d in e]) * 1000
    op = avg([ph(d, "phase:Dispatch:open")[1] for d in e]) * 1000
    out["add"] = dict(wall=wall, fn=fn, commit=cm, open=op, client=wall - fn - cm - op)
    b = load("postgres", "bulk")
    wall = avg([1e6 / rate(d) for d in b])  # insertsPerSec counts jobs, so this is per job (100 per call, one caller)
    fn = avg([ph(d, "phase:DispatchMany:function")[1] for d in b]) * 10
    cm = avg([ph(d, "phase:DispatchMany:commit")[1] for d in b]) * 10
    op = avg([ph(d, "phase:DispatchMany:open")[1] for d in b]) * 10
    out["bulk"] = dict(wall=wall, fn=fn, commit=cm, open=op, client=wall - fn - cm - op)
    w = load("postgres", "drain-w1")
    cl, fi = [], []
    for d in w:
        n = d["jobs"]
        wl = 1e6 / drain_rate(d)
        c_fn = ph(d, "phase:ReserveAndBegin:function"); c_cm = ph(d, "phase:ReserveAndBegin:commit"); c_op = ph(d, "phase:ReserveAndBegin:open")
        cl.append(dict(wall=wl, calls=c_fn[0], fn=c_fn[0] * c_fn[1] * 1000 / n, commit=c_cm[0] * c_cm[1] * 1000 / n, open=c_op[0] * c_op[1] * 1000 / n,
                       percall_fn=c_fn[1] * 1000, percall_commit=c_cm[1] * 1000))
        tot = {k: 0.0 for k in ("fn", "commit", "open")}; calls = 0
        for name in ("Finish", "FinishMany"):
            c, m = ph(d, f"phase:{name}:function"); calls += c; tot["fn"] += c * m
            c, m = ph(d, f"phase:{name}:commit"); tot["commit"] += c * m
            c, m = ph(d, f"phase:{name}:open"); tot["open"] += c * m
        fi.append(dict(calls=calls, jobs_per_call=n / calls, fn=tot["fn"] * 1000 / n, commit=tot["commit"] * 1000 / n, open=tot["open"] * 1000 / n,
                       percall_fn=tot["fn"] * 1000 / calls, percall_commit=tot["commit"] * 1000 / calls))
    out["claim"] = {k: avg([x[k] for x in cl]) for k in cl[0]}
    out["finish"] = {k: avg([x[k] for x in fi]) for k in fi[0]}
    # housekeeping inside the drain window, per job: CleanupBatch (statements+commit), PublishPresence
    hk = []
    for d in w:
        t = 0.0
        for name, parts in (("CleanupBatch", ("statements", "commit", "open")), ("PublishPresence", ("function", "commit", "open"))):
            for p in parts:
                c, m = ph(d, f"phase:{name}:{p}"); t += c * m
        hk.append(t * 1000 / d["jobs"])
    out["housekeeping"] = avg(hk)
    # function-time split for a single add: Stage 3 a3 self times (older build, 300 jobs; shares only)
    f3 = {r["funcname"]: r["self_time"] for r in json.load(open(S3))}
    tot = sum(v for k, v in f3.items() if not k.startswith("pg_stat"))
    grp = {
        "job rows (INSERT jobs/payloads/generations/events; core body)": f3["rw_dispatch_core_v4"],
        "receipt insert (storage_commands)": f3["rw_receipt_v1"],
        "gate (rw_gate: controls/epoch checks)": f3["rw_gate_v1"],
        "decided trigger (storage_commands_assert_decided)": f3["storage_commands_assert_decided"],
        "finalize (receipt UPDATE)": f3["rw_finalize_v1"],
        "wrapper + frame + helpers": f3["dispatch_v4"] + f3["rw_frame_v1"] + f3["rw_ms_v1"] + f3["rw_payload_profile_check"] + f3["ms_ceil"] + f3["ms_floor"],
    }
    out["split"] = {k: v / tot for k, v in grp.items()}
    out["f3_total_ms_per_call"] = tot / 300
    return out


# ---------------------------------------------------------------- SQLite
def sq():
    out = {}
    e = load("sqlite", "enqueue-c1"); b = load("sqlite", "bulk"); w = load("sqlite", "drain-w1")

    def per(d, op, parts, div):
        return {p: ph(d, f"phase:{op}:{p}")[1] * 1000 / div for p in parts}

    parts = ("beginImmediate", "writerQueue", "statements", "commit", "driverLane")
    r = {p: avg([per(d, "Dispatch", parts, 1)[p] for d in e]) for p in parts}
    r["wall"] = avg([1e6 / rate(d) for d in e]); r["client"] = r["wall"] - sum(r[p] for p in parts)
    out["add"] = r
    r = {p: avg([per(d, "DispatchMany", parts, 100)[p] for d in b]) for p in parts}
    r["wall"] = avg([1e6 / rate(d) for d in b]); r["client"] = r["wall"] - sum(r[p] for p in parts)
    out["bulk"] = r

    def drain(op_names):
        res = []
        for d in w:
            n = d["jobs"]; t = {p: 0.0 for p in parts}; calls = 0
            for op in op_names:
                for p in parts:
                    c, m = ph(d, f"phase:{op}:{p}")
                    t[p] += c * m * 1000 / n
                    if p == "statements": calls += c
            t["calls"] = calls; res.append(t)
        return {k: avg([x[k] for x in res]) for k in res[0]}
    out["claim"] = drain(["ReserveAndBegin"]); out["finish"] = drain(["Finish", "FinishMany"])
    out["wall_drain"] = avg([1e6 / drain_rate(d) for d in w])
    # per-statement profile (SQLite step time only, windows differ from phase "statements", which also covers parameter binding)
    prof = {}
    for test, ds in (("enqueue-c1", e), ("bulk", b), ("drain-w1", w)):
        agg = {}
        for d in ds:
            for s in d["sqlite"]["statementProfile"]:
                a = agg.setdefault(s["statementPrefix"][:60], [0, 0.0]); a[0] += s["calls"]; a[1] += s["elapsedMs"]
        div = {"enqueue-c1": 2 * 2000, "bulk": 2 * 20000, "drain-w1": 2 * 3000}[test]  # per job over both rounds
        prof[test] = sorted(((k, v[0] / len(ds), v[1] * 1000 / div) for k, v in agg.items()), key=lambda x: -x[2])
    out["prof"] = prof
    return out


# ---------------------------------------------------------------- Redis
def parse_cmdstats(name):
    rows = {}
    for l in open(H / f"redis-cmds/{name}.commandstats"):
        m = re.match(r"cmdstat_(\S+):calls=(\d+),usec=(\d+)", l)
        if m: rows[m[1]] = (int(m[2]), int(m[3]))
    return rows


def rd():
    out = {}
    e = load("redis", "enqueue-c1"); b = load("redis", "bulk"); w = load("redis", "drain-w1")
    ce, cb, cd = parse_cmdstats("enqueue-c1"), parse_cmdstats("bulk"), parse_cmdstats("drain-w1")
    out["add"] = dict(wall=avg([1e6 / rate(d) for d in e]), script=ce["evalsha"][1] / 2000, nested_n=0)
    out["bulk"] = dict(wall=avg([1e6 / rate(d) for d in b]), script=cb["evalsha"][1] / 20000)
    out["drain_wall"] = avg([1e6 / drain_rate(d) for d in w])
    stage = lambda k: avg([d["trace"][k]["meanMs"] for d in w]) * 1000
    out["reserved_to_finished"] = stage("stage:reserved->finished"); out["handler_to_finished"] = stage("stage:handlerInvoked->finished")
    out["reserved_to_handler"] = stage("stage:reserved->handlerInvoked")

    def per_call(cs, calls, skip=("evalsha", "info", "config|get", "client|setinfo")):
        # commands issued from inside the script (everything but the script call and connection chatter), per script call
        return {k: (v[0] / calls, v[1] / calls) for k, v in cs.items() if k not in skip and v[0] / calls >= 0.001}
    out["add_cmds"] = per_call(ce, 2000); out["bulk_cmds"] = per_call(cb, 20000)
    # drain: remove the 30 seeding DispatchMany calls (3,000 jobs) using the bulk run's per-job rates (inferred), housekeeping scripts stay in
    seed = {k: (v[0] * 3000 / 20000, v[1] * 3000 / 20000) for k, v in cb.items()}
    net = {k: (cd[k][0] - seed.get(k, (0, 0))[0], cd[k][1] - seed.get(k, (0, 0))[1]) for k in cd}
    out["cf_cmds"] = {k: (v[0] / 3000, v[1] / 3000) for k, v in net.items() if k not in ("info", "config|get", "client|setinfo") and v[0] / 3000 >= 0.005}
    out["cf_script_us"] = net["evalsha"][1] / 3000
    out["cf_script_calls"] = net["evalsha"][0] / 3000
    nest = lambda c: sum(v[1] for k, v in c.items() if k != "evalsha")
    out["add_nested_us"], out["bulk_nested_us"], out["cf_nested_us"] = nest(out["add_cmds"]), nest(out["bulk_cmds"]), nest(out["cf_cmds"])
    out["add_n"], out["bulk_n"], out["cf_n"] = (sum(v[0] for k, v in c.items() if k != "evalsha") for c in (out["add_cmds"], out["bulk_cmds"], out["cf_cmds"]))
    return out


def top(cmds, n=8):
    return sorted(((k, v[0], v[1]) for k, v in cmds.items() if k != "evalsha"), key=lambda x: -x[1])[:n]


def fmt_cmds(cmds, n=8):
    return "\n".join(f"| {k} | {c:.2f} | {u:.1f} |" for k, c, u in top(cmds, n))


if __name__ == "__main__":
    P, Q, R = pg(), sq(), rd()
    print("PG", json.dumps({k: v for k, v in P.items() if k != "split"}, indent=1, default=round))
    for k, v in P["split"].items(): print(f"  {v*100:.1f}%  {k}")
    print("SQLITE", json.dumps({k: v for k, v in Q.items() if k != "prof"}, indent=1))
    for t, rows in Q["prof"].items():
        print(t)
        for k, c, u in rows[:12]: print(f"   {u:7.1f} us/job  {c:8.0f} calls  {k}")
    print("REDIS", json.dumps({k: v for k, v in R.items() if "cmds" not in k}, indent=1))
    for n in ("add_cmds", "bulk_cmds", "cf_cmds"):
        print(n); print(fmt_cmds(R[n], 14))
