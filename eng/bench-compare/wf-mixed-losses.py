"""Diagnose mixed-hour handler returns. This does not decide the safety gate."""

import json
import re
import sys
from pathlib import Path


UUID = r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}"
EVENTS = {
    "authorityLost": re.compile(
        rf"Runwick\.Worker\.WorkerEngine\[1003\] Attempt ({UUID}) of job ({UUID}) "
        r"lost authority \(([^)]+)\); handler still running: (True|False)\.", re.I),
    "settlementUnresolved": re.compile(
        rf"Runwick\.Worker\.WorkerEngine\[1004\] Finish of attempt ({UUID}) of job ({UUID}) "
        r"\(([^)]+)\) unresolved after (\d+) ms\.", re.I),
}


def correlate(result, lines):
    if result["scenario"] != "c" or result["arm"] != "mixed":
        raise ValueError("expected a mixed C result")
    safety = result["safety"]
    attempts = {}
    for number, line in enumerate(lines, 1):
        for kind, pattern in EVENTS.items():
            match = pattern.search(line)
            if not match:
                continue
            attempt, job, reason, detail = match.groups()
            key = job.lower(), attempt.lower()
            record = attempts.setdefault(key, {"jobId": key[0], "attemptId": key[1]})
            event = ({"reason": reason, "handlerStillRunning": detail.lower() == "true"}
                     if kind == "authorityLost" else {"outcome": reason, "elapsedMs": int(detail)})
            record.setdefault(kind, []).append({"line": number, **event})

    # Older captures have only aggregate counts. Never synthesize a join from
    # their totals or infer absence of a loss from the rate-limited log.
    samples = None
    if "ordinaryReturnMismatches" in safety or "ordinaryReturnSamples" in safety:
        count = safety["ordinaryReturnMismatches"]
        rows = safety["ordinaryReturnSamples"]
        if type(count) is not int or count < 0 or not isinstance(rows, list) or len(rows) != min(20, count):
            raise ValueError("inconsistent return sample count")
        samples = []
        seen = set()
        for row in rows:
            seq, job, returns = row["sequence"], row["jobId"], row["returns"]
            if type(seq) is not int or seq in seen or type(returns) is not int or returns < 0:
                raise ValueError("invalid return sample")
            seen.add(seq)
            if job is not None:
                if not re.fullmatch(UUID, job, re.I) or seq % 2 or returns == 1:
                    raise ValueError("invalid accepted job anomaly")
                job = job.lower()
            samples.append({"sequence": seq, "jobId": job, "returns": returns,
                            "loggedLossAttemptIds": [a for (j, a), record in attempts.items()
                                                     if j == job and "authorityLost" in record]})
    return {"reportedAuthorityLost": safety.get("authorityLost", result.get("counters", {}).get("authorityLost")),
            "loggedLossAttempts": sum("authorityLost" in r for r in attempts.values()),
            "loggedAttempts": list(attempts.values()), "ordinaryReturnMismatches": safety.get("ordinaryReturnMismatches"),
            "returnSamples": samples}


if __name__ == "__main__":
    with Path(sys.argv[2]).open() as log:
        print(json.dumps(correlate(json.loads(Path(sys.argv[1]).read_text()), log), indent=2))
