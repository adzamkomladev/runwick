import glob,json,re,statistics as st,sys
for store in("postgres","redis","sqlite"):
    print("##",store)
    R={}
    for f in glob.glob(f"{store}/r*-*.json"):
        if f.endswith(".load.json"):continue
        m=re.match(r"r(\d+)-(.+)-(\w)\.json",f.split('/')[-1]);j=json.load(open(f))
        l=json.load(open(f[:-5]+".load.json"))["before"]["load"].split()[0]
        rate=j.get("insertsPerSec",j.get("completionsPerSec",0));cpu=(j.get("window") or {}).get("storeCpuMsPerJob")
        R.setdefault(m[2],{}).setdefault(int(m[1]),{})[m[3]]=(rate,float(l),cpu)
    for t,rs in R.items():
        vals=[v[0] for r in rs.values() for v in r.values()]
        ratios=[r["a"][0]/r["b"][0] for r in rs.values() if "a" in r and "b" in r and r["b"][0]]
        cpus=[v[2] for r in rs.values() for v in r.values() if v[2] is not None]
        loads=[v[1] for r in rs.values() for v in r.values()]
        print(f"{t}: n={len(vals)} median {st.median(vals):.0f} range {min(vals):.0f}-{max(vals):.0f} | A/A ratio median {st.median(ratios):.3f} range {min(ratios):.3f}-{max(ratios):.3f} (n={len(ratios)}) | cpu ms/job {st.median(cpus) if cpus else float('nan'):.3f} | load {min(loads):.1f}-{max(loads):.1f}")
