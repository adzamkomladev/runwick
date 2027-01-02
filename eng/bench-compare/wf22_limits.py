"""S8 screening limits. Management call timings exclude rendering and HTTP."""


def viewer_calls(steps):
    return ["list", "detail", "timeline", "compare", "stats"] + (["nextPage"] if steps > 1 else [])


def screen(meta, test, arm, summary, samples):
    if (test, arm) == ("parked", "p100000"):
        ratios = [("due to claim p99", "pairedRatio", "<=", 1.2)]
    elif (test, arm) == ("archive", "a10"):
        ratios = [("cold resume p99", "pairedRatio", "<=", 1.1),
                  ("warm resume p99", "warmP99Ratio", "<=", 1.1)]
    elif arm == "viewers":
        ratios = [("throughput", "pairedRatio", ">=", 0.9)]
    else:
        return None

    rounds = meta["pairs"]
    if (meta["quick"] or rounds < 5 or meta["producerCalls"] != 8
            or any(summary[key]["pairs"] != rounds for _, key, _, _ in ratios)):
        return {"status": "insufficient evidence"}

    checks = [(name, summary[key]["median"], op, limit) for name, key, op, limit in ratios]
    if arm == "viewers":
        for name in viewer_calls(3 if test == "viewers-s3" else 1):
            for percentile, limit in (("p95", 250), ("p99", 1000)):
                worst = max(j["viewers"]["calls"][name][percentile] for _, j in samples)
                checks.append((f"management {name} worst {percentile} ms", worst, "<=", limit))

    results = {name: dict(value=v, operator=op, limit=limit, met=v <= limit if op == "<=" else v >= limit)
               for name, v, op, limit in checks}
    return {"status": "within limits" if all(c["met"] for c in results.values()) else "miss",
            "checks": results}
