import re,sys,statistics as st,collections
for f in ['pg','redis','sqlite']:
    d=collections.defaultdict(list)
    for l in open(f'bench-{f}.log'):
        m=re.match(r'(\S+)\s+(\S+)\s+([\d.]+) jobs/s\s+storeCPU\s+([\d.]+) ms/job\s+clientCPU\s+([\d.]+) ms/job\s+load=([\d.]+)',l)
        if m: d[(m[1],m[2])].append(tuple(map(float,m.groups()[2:])))
    print('==',f)
    for (a,t),v in d.items():
        r=[x[0] for x in v]
        print(a,t,'med',round(st.median(r),1),'store',round(st.median(x[1] for x in v),3),'client',round(st.median(x[2] for x in v),3),'load',min(x[3] for x in v),max(x[3] for x in v))
        b=a.replace('new','base') if 'new' in a else None
        if a.endswith('-new') or a.endswith('new-comb') or a.endswith('nobuf'):
            base=d[(a.split('-')[0]+'-base',t)]
            rat=[round(x[0]/y[0],2) for x,y in zip(v,base)]
            print('   ratio/round',rat,'median',st.median(rat))
