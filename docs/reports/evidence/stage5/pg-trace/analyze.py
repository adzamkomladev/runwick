#!/usr/bin/env python3
"""Classify P2 raw runs into the four buckets and print/emit the report tables."""
import argparse, glob, json, os, statistics as st

FUNCS = {
    "claim": {"reserve_and_begin_v3", "reserve_and_begin_v2", "reserve_and_begin_v1",
              "rw_claim_plain_v2", "rw_claim_plain_v1", "rw_reserve_job_v1", "rw_begin_job_v1"},
    "finish": {"finish_many_v3", "finish_many_v2", "finish_many_v1", "finish_v3", "finish_v2", "finish_v1",
               "rw_finish_plain_v1", "rw_finish_job_v1", "rw_close_v1", "rw_finish_plan_v1", "rw_discard_receipt_v1"},
    "receipt": {"rw_receipt_v1", "rw_finalize_v1"},
    "trigger": {"storage_commands_assert_decided"},
}
BUCKETS = ["receipt", "trigger", "claim", "finish", "other"]
LABEL = {"receipt": "Receipt admission", "trigger": "Decided trigger", "claim": "Claim",
         "finish": "Finish", "other": "Gate / utility / startup"}


def func_bucket(name):
    for b, names in FUNCS.items():
        if name in names:
            return b
    return "other"


def stmt_bucket(s):
    q = " ".join(s["query"].split())
    top = bool(s["toplevel"])
    if top and q.startswith("SELECT * FROM runwick."):
        fn = q.split("runwick.", 1)[1].split("(", 1)[0]
        b = func_bucket(fn)
        return ("inclusive", b)
    if "NEW.application" in q and "storage_commands" in q:
        return ("leaf", "trigger")
    if "c.retention_class = CASE p_class" in q:
        return ("leaf", "receipt")
    if q.startswith("INSERT INTO runwick.storage_commands"):
        return ("leaf", "receipt")
    if q.startswith("UPDATE runwick.storage_commands"):
        return ("leaf", "receipt")
    if q.startswith("SELECT runwick.rw_finalize_v1"):
        return ("wrapper", "receipt")
    if "WITH s AS MATERIALIZED" in q and "x.ord, x.job_id, x.token" in q:
        return ("leaf", "claim")
    if "WITH s AS MATERIALIZED" in q and "x.ord, x.command_id, x.job_id" in q:
        return ("leaf", "finish")
    if q.startswith("UPDATE runwick.job_attempts AS a SET usage"):
        return ("leaf", "finish")
    if q.startswith("UPDATE runwick.job_attempts"):
        return ("leaf", "finish")
    if "FOR KEY SHARE" in q and ('"job_generations"' in q or '"job_attempts"' in q):
        return ("leaf", "claim")
    if "p_after_job_id" in q or "c.eligible_at" in q or "p_defer_jitters_ms" in q or "v_closing" in q:
        return ("leaf", "claim")
    if "started_count >= g.max_executions" in q or "g.started_count >= g.max_executions" in q:
        return ("leaf", "claim")
    if "p_job_ids" in q or "v_pending" in q or "v_done" in q or "p_outcomes" in q or "rw_finish_plan_v1" in q:
        return ("leaf", "finish")
    if "payload_utf8" in q or "job_payloads AS p" in q:
        return ("leaf", "claim")
    if "queue_controls" in q or "v_first_blocked" in q:
        return ("leaf", "claim")
    if "store_metadata" in q or "application_controls" in q:
        return ("leaf", "other")
    if q.startswith("COMMIT") or q.startswith("BEGIN") or q.startswith("ROLLBACK") or "set_config" in q:
        return ("leaf", "other")
    if "rw_ms_v1" in q or "date_part" in q:
        return ("leaf", "other")
    if "worker_" in q or "cleanup_" in q or "schema_migrations" in q or "pg_" in q or "LISTEN" in q:
        return ("leaf", "other")
    if "runwick.rw_finish_plan_v1" in q:
        return ("leaf", "finish")
    return ("leaf", "other")


def analyze(path):
    r = json.load(open(path))
    n = r["n"]
    f = r["final"]
    b = r["baseline"]
    out = {"path": path, "arm": r["arm"], "round": r["round"], "n": n, "slots": r["slots"],
           "claimAhead": r["claimAhead"], "claimsInFlight": r["claimsInFlight"], "usage": r["usage"],
           "hostLoad": r["hostLoad1mBefore"], "dirtyAfterReset": r["dirtyTableCountersAfterReset"]}
    h = r.get("drain") or {}
    led = r.get("ledger") or {}
    out["drainSeconds"] = led.get("firstHandlerToLastFinishSeconds")
    out["workerSeconds"] = h.get("seconds")
    out["wallSeconds"] = r.get("drainWallSeconds")
    out["jobsPerSec"] = (n / out["drainSeconds"]) if out.get("drainSeconds") else None
    out["returnToConfirm"] = led.get("returnToConfirmMs")
    tr = (h.get("trace") or {}).get("stage:handlerInvoked->finished")
    out["returnToConfirmTrace"] = tr
    out["claimsHighWater"] = h.get("claimsInFlightHighWater")
    out["harnessBatchClaims"] = h.get("batchClaims")
    out["harnessFinishManyCalls"] = h.get("finishManyCalls")

    # ---- function self time by bucket
    fsum = {k: 0.0 for k in BUCKETS}
    fdetail = []
    for row in f["functions"]:
        bkt = func_bucket(row["funcname"])
        fsum[bkt] += row["self_time"]
        fdetail.append({"name": row["funcname"], "calls": row["calls"], "selfMs": row["self_time"],
                        "totalMs": row["total_time"], "bucket": bkt})
    ftot = sum(fsum.values())
    out["funcTotalMs"] = ftot
    out["funcBucketMsPerJob"] = {k: fsum[k] / n for k in BUCKETS}
    out["funcBucketShare"] = {k: (fsum[k] / ftot if ftot else 0) for k in BUCKETS}
    out["funcDetail"] = fdetail

    # ---- statements: leaf SQL exec / WAL / FPI by bucket, top rows
    ssum = {k: {"exec": 0.0, "plan": 0.0, "wal": 0.0, "fpi": 0, "calls": 0} for k in BUCKETS}
    inc = {"exec": 0.0, "plan": 0.0, "wal": 0.0, "fpi": 0}
    wrappers = {"exec": 0.0, "plan": 0.0, "wal": 0.0, "fpi": 0}
    top = []
    claim_calls = finish_calls = 0
    commit_ms = 0.0
    for s in f["statements"]:
        kind, bkt = stmt_bucket(s)
        exec_ms = s["total_exec_time"]
        plan_ms = s.get("total_plan_time") or 0.0
        wal = float(s["wal_bytes"])
        fpi = int(s["wal_fpi"])
        top.append({"kind": kind, "bucket": bkt, "calls": s["calls"], "execMs": exec_ms,
                    "planMs": plan_ms, "walB": wal, "fpi": fpi,
                    "query": " ".join(s["query"].split())[:220]})
        if kind == "leaf":
            ssum[bkt]["exec"] += exec_ms
            ssum[bkt]["plan"] += plan_ms
            ssum[bkt]["wal"] += wal
            ssum[bkt]["fpi"] += fpi
            ssum[bkt]["calls"] += s["calls"]
        elif kind == "wrapper":
            wrappers["exec"] += exec_ms
            wrappers["plan"] += plan_ms
            wrappers["wal"] += wal
            wrappers["fpi"] += fpi
        elif kind == "inclusive":
            inc["exec"] += exec_ms
            inc["plan"] += plan_ms
            inc["wal"] += wal
            inc["fpi"] += fpi
        q = " ".join(s["query"].split())
        if q.startswith("SELECT * FROM runwick.reserve_and_begin_v3"):
            claim_calls += s["calls"]
        if q.startswith("SELECT * FROM runwick.finish_many_v3") or q.startswith("SELECT * FROM runwick.finish_v3"):
            finish_calls += s["calls"]
        if q == "COMMIT":
            commit_ms += exec_ms
    out["leafBucketMsPerJob"] = {k: ssum[k]["exec"] / n for k in BUCKETS}
    out["planBucketMsPerJob"] = {k: ssum[k]["plan"] / n for k in BUCKETS}
    out["planTotalMs"] = sum(v["plan"] for v in ssum.values())
    out["planTotalMsPerJob"] = out["planTotalMs"] / n
    out["leafBucketWalPerJob"] = {k: ssum[k]["wal"] / n for k in BUCKETS}
    out["leafBucketFpiPerJob"] = {k: ssum[k]["fpi"] / n for k in BUCKETS}
    out["leafBucketFpiBytesPerJob"] = {k: ssum[k]["fpi"] * 8192 / n for k in BUCKETS}
    out["leafTotalExecMs"] = sum(v["exec"] for v in ssum.values())
    out["inclusiveExecMs"] = inc["exec"]
    out["wrapperExecMs"] = wrappers["exec"]
    out["topStatements"] = sorted(top, key=lambda x: -x["execMs"])
    out["claimCalls"] = claim_calls
    out["finishCalls"] = finish_calls
    out["jobsPerClaim"] = n / claim_calls if claim_calls else None
    out["jobsPerFinish"] = n / finish_calls if finish_calls else None
    out["commitMsPerJob"] = commit_ms / n

    # ---- overall counters
    d = r["delta"]
    out["walBytesPerJob"] = d["wal"]["wal_bytes"] / n
    out["walRecordsPerJob"] = d["wal"]["wal_records"] / n
    out["walFpiPerJob"] = d["wal"]["wal_fpi"] / n
    out["walFpiBytesPerJob"] = d["wal"]["wal_fpi"] * 8192 / n
    out["db"] = {k: v / n for k, v in d["db"].items()}
    io = d["io_wal"]
    out["walWritesPerJob"] = sum(v["writes"] for v in io.values()) / n
    out["walWriteBytesPerJob"] = sum(v["write_bytes"] for v in io.values()) / n
    out["walFsyncsPerJob"] = sum(v["fsyncs"] for v in io.values()) / n
    out["walFsyncMsPerJob"] = sum(v["fsync_time"] for v in io.values()) / n
    out["walWriteMsPerJob"] = sum(v["write_time"] for v in io.values()) / n
    out["waits"] = {"rows": r["waits"]["rows"], "byType": r["waits"]["byType"],
                    "instants": r["waits"]["sampleInstants"], "lockSamples": len(r["waits"]["lock"])}
    # sampled lock wait per top-level operation
    lock_by = {}
    for w in r["waits"]["lock"]:
        q = w["query"].upper()
        k = "claim" if "RESERVE_AND_BEGIN" in q else "finish" if "FINISH_MANY" in q or "FINISH_V3" in q else "other"
        lock_by[k] = lock_by.get(k, 0) + 1
    out["lockSamplesByOp"] = lock_by
    out["lockMsPerJob"] = {k: (v * r["sampleMs"] / 1000.0) / n for k, v in lock_by.items()}

    # ---- table writes and HOT share by bucket
    tw = {k: {"ins": 0, "upd": 0, "hot": 0, "del": 0} for k in BUCKETS}
    tables = []
    for t in f["tables"]:
        name = t["relname"]
        ins, upd, hot, dele = t["n_tup_ins"], t["n_tup_upd"], t["n_tup_hot_upd"], t["n_tup_del"]
        alloc = []
        if name == "job_attempts":
            alloc = [("claim", ins, 0, 0, 0), ("finish", 0, upd, hot, 0)]
        elif name == "jobs":
            alloc = [("claim", 0, upd / 2, hot / 2, 0), ("finish", 0, upd / 2, hot / 2, 0)]
        elif name == "job_generations":
            alloc = [("claim", ins, upd, hot, dele)]
        elif name == "queue_events":
            alloc = [("claim", ins * 2 / 3, 0, 0, 0), ("finish", ins / 3, 0, 0, 0)]
        elif name in ("storage_commands_ownership", "storage_commands_durable"):
            alloc = [("receipt", ins, upd, hot, dele)]
        else:
            alloc = [("other", ins, upd, hot, dele)]
        for bkt, i2, u2, h2, d2 in alloc:
            tw[bkt]["ins"] += i2
            tw[bkt]["upd"] += u2
            tw[bkt]["hot"] += h2
            tw[bkt]["del"] += d2
        if ins or upd or dele:
            tables.append({"table": name, "ins": ins, "upd": upd, "hot": hot, "del": dele,
                           "hotShare": (hot / upd if upd else None)})
    out["tables"] = tables
    out["bucketWritesPerJob"] = {k: {kk: vv / n for kk, vv in tw[k].items()} for k in BUCKETS}
    out["bucketHotShare"] = {k: (tw[k]["hot"] / tw[k]["upd"] if tw[k]["upd"] else None) for k in BUCKETS}
    all_upd = sum(v["upd"] for v in tw.values())
    all_hot = sum(v["hot"] for v in tw.values())
    out["allUpdPerJob"] = all_upd / n
    out["allHotPerJob"] = all_hot / n
    out["allHotShare"] = all_hot / all_upd if all_upd else None

    # reconciliation
    out["reconcile"] = {
        "funcTotalMs": ftot,
        "inclusiveExecMs": inc["exec"],
        "inclusivePlanMs": inc["plan"],
        "leafExecMs": out["leafTotalExecMs"],
        "leafPlanMs": out["planTotalMs"],
        "wrapperExecMs": wrappers["exec"],
        "wrapperPlanMs": wrappers["plan"],
        "leafPlusWrapperMs": out["leafTotalExecMs"] + wrappers["exec"],
        "walLeaf": sum(v["wal"] for v in ssum.values()),
        "walTotal": d["wal"]["wal_bytes"],
        "fpiLeaf": sum(v["fpi"] for v in ssum.values()),
        "fpiTotal": d["wal"]["wal_fpi"],
        "activeMs": d["db"]["active_time"],
        "sessionMs": d["db"]["session_time"],
    }
    return out


def med(vals):
    vals = [v for v in vals if v is not None]
    return st.median(vals) if vals else None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("raw", nargs="+")
    ap.add_argument("--out")
    a = ap.parse_args()
    paths = []
    for p in a.raw:
        paths.extend(sorted(glob.glob(p)))
    runs = [analyze(p) for p in paths]
    by_arm = {}
    for r in runs:
        by_arm.setdefault(r["arm"], []).append(r)
    summary = {"runs": runs, "byArm": {}}
    for arm, rs in by_arm.items():
        s = {
            "rounds": len(rs),
            "drainSeconds": [r["drainSeconds"] for r in rs],
            "jobsPerSec": [r["jobsPerSec"] for r in rs],
            "walBytesPerJob": [r["walBytesPerJob"] for r in rs],
            "funcMsPerJob": [r["funcTotalMs"] / r["n"] for r in rs],
            "retP99": [(r["returnToConfirm"] or {}).get("p99") for r in rs],
        }
        s["median"] = {k: med(v) for k, v in s.items() if isinstance(v, list)}
        summary["byArm"][arm] = s
    print(json.dumps(summary["byArm"], indent=1, default=str))
    if a.out:
        json.dump(summary, open(a.out, "w"), indent=1)
    # quick per-run bucket table
    for r in runs:
        print(f"\n## {r['arm']} r{r['round']}  drain={r['drainSeconds']:.2f}s  {r['jobsPerSec']:.0f}/s  "
              f"func={r['funcTotalMs']/r['n']:.3f}ms/job  leaf={r['leafTotalExecMs']/r['n']:.3f}ms/job  "
              f"WAL={r['walBytesPerJob']:.0f}B/job  FPI={r['walFpiPerJob']:.4f}  HOT={r['allHotShare'] or 0:.1%}")
        print(f"| bucket | func ms/job | share | leaf ms/job | WAL B/job | FPI B/job | upd/job | HOT |")
        for b in BUCKETS:
            print(f"| {LABEL[b]} | {r['funcBucketMsPerJob'][b]:.3f} | {r['funcBucketShare'][b]:.1%} | "
                  f"{r['leafBucketMsPerJob'][b]:.3f} | {r['leafBucketWalPerJob'][b]:.0f} | "
                  f"{r['leafBucketFpiBytesPerJob'][b]:.1f} | {r['bucketWritesPerJob'][b]['upd']:.2f} | "
                  f"{(r['bucketHotShare'][b] or 0):.1%} |")
        print(f"| TOTAL | {r['funcTotalMs']/r['n']:.3f} | 100% | {r['leafTotalExecMs']/r['n']:.3f} | "
              f"{r['walBytesPerJob']:.0f} | {r['walFpiBytesPerJob']:.1f} | {r['allUpdPerJob']:.2f} | {r['allHotShare']:.1%} |")
        print("batch: jobs/claim=%.2f jobs/finish=%.2f  p99 ret=%.0fms  commit=%.4fms  fsync=%.4fms  lockSamples=%d"
              % (r["jobsPerClaim"] or 0, r["jobsPerFinish"] or 0, (r["returnToConfirm"] or {}).get("p99") or 0,
                 r["commitMsPerJob"], r["walFsyncMsPerJob"], r["waits"]["lockSamples"]))


if __name__ == "__main__":
    main()
