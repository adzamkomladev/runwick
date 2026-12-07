import sys, json, subprocess
B = {"c1": 26291, "c16": 26629, "bulk": 19683, "drain16": 53944}
for k in B:
    L = open(f"runs/{k}-trace/ta.txt").read().splitlines(); tot = int(L[0].split()[1]); out = [f"{k}: counters {B[k]} B per add; ticks total {tot} (shares scaled)"]
    out.append("== by type (B/add)")
    for l in [x for x in L if x.startswith("TYPE")][:15]:
        _, v, t = l.split("\t"); out.append(f"{int(v)/tot*B[k]:9.0f}  {t}")
    out.append("== by type and Runwick/SE stack (B/add)")
    for l in [x for x in L if x.startswith("STACK")][:30]:
        _, v, t = l.split("\t", 2); out.append(f"{int(v)/tot*B[k]:9.0f}  {t[:230]}")
    open(f"runs/{k}-trace/alloc-summary.txt", "w").write("\n".join(out) + "\n")
