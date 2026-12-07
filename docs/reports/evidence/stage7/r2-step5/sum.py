import re,glob,json,statistics as S
def cs(f):
    t=open(f).read(); m=re.search(r'cmdstat_evalsha:calls=(\d+),usec=(\d+)',t); return int(m[1]),int(m[2])
def tm(f):
    t=open(f).read(); u=float(re.search(r'User time \(seconds\): ([\d.]+)',t)[1]); s=float(re.search(r'System time \(seconds\): ([\d.]+)',t)[1]); return u+s
for arm in ('always','everysec'):
  res=[]
  for r in (1,2,3):
    a,b=f'{arm}-10000-{r}',f'{arm}-50000-{r}'
    dn=40000
    (c1,u1),(c2,u2)=cs(a+'.cstats'),cs(b+'.cstats')
    cpu=(tm(b+'.time')-tm(a+'.time'))/dn*1e6
    jps=json.load(open(b+'.json'))['insertsPerSec']
    res.append((jps,1e6/jps,(u2-u1)/dn,(c2-c1)/(dn/100),cpu))
    print(arm,r,'jobs/s %.0f wall_us %.0f redis_us/job %.1f calls %.0f cpu_us/job %.0f'%res[-1])
  print(arm,'median',[round(S.median(x[i] for x in res),1) for i in range(5)])
