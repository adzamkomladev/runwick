import json,sys,re,os
r=sys.argv[1]; d=json.load(open(r+'/result.json'))
prog=dict((a,b) for a,b in d['progress'])
def cum(s):
    ks=[k for k in prog if k<=s]; return prog[max(ks)] if ks else 0
import re as _re
ph={m.group(1):int(m.group(2))/1000 for m in (_re.match(r'@@PHASE (\S+) (\d+)',l) for l in open(r+'/bench.log')) if m}
t0=ph['timed-start']; ws=float(open(r+'/win-start').read())-t0; we=float(open(r+'/win-end').read())-t0
def interp(t):
    ks=sorted(prog); lo=max([k for k in ks if k<=t] or [0]); hi=min([k for k in ks if k>t] or [ks[-1]])
    a=prog.get(lo,0); b=prog[hi]; return a if hi==lo else a+(b-a)*(t-lo)/(hi-lo)
jobs=round(interp(we)-interp(ws))
def rd(p):
    return {l.split()[0]:int(l.split()[1]) for l in open(p) if l.split()[0] in ('usage_usec','user_usec','system_usec')}
a=rd(r+'/cgcpu-before.txt'); b=rd(r+'/cgcpu-after.txt')
sv=(b['usage_usec']-a['usage_usec'])/1e6
def st(p):
    f=open(p).read().split(')')[1].split(); return int(f[11]),int(f[12])
u0,s0=st(r+'/benchstat-before.txt'); u1,s1=st(r+'/benchstat-after.txt')
cl=((u1-u0)+(s1-s0))/100
wt=float(open(r+'/win-end').read())-float(open(r+'/win-start').read())
print(r,'window %.1f s,'%(we-ws),'rate %.0f/s'%d['completionsPerSec'],'jobs in 10s window',jobs, 'load',[open(r+'/'+x).read().split()[0] for x in ('load-before.txt','load-mid.txt','load-after.txt')])
print(' claims %d (%.2f jobs/claim)  finishMany %d (%.2f jobs/call)  finishesSent %d  combinedCalls %s'%(d['batchClaims'],d['jobs']/d['batchClaims'],d['finishManyCalls'],d['jobs']/max(1,d['finishManyCalls']),d['finishesSent'],d.get('combinedCalls')))
if jobs:
    print(' server cgroup CPU in window %.2f s (%.2f cores) = %.0f us/job ; bench-reported %.0f us/job (whole drain)'%(sv,sv/wt,sv/jobs*1e6,d['window']['storeCpuMsPerJob']*1000))
    print(' client process CPU in window %.2f s (%.2f cores) = %.0f us/job (user %.2f sys %.2f)'%(cl,cl/wt,cl/jobs*1e6,(u1-u0)/100,(s1-s0)/100))
g=d['gc']; print(' GC: allocated %.1f KB/job, gen0 %d (1 per %.0f jobs), gen1 %d gen2 %d, pause %.0f us/job (%.1f%%)'%(g['allocatedMB']*1024/d['jobs'],g['gen0'],d['jobs']/max(1,g['gen0']),g['gen1'],g['gen2'],g['pauseTotalMs']*1000/d['jobs'],g['pauseTimePercentage']))
if 'lease' in d and 'storeCounters' in d['lease']:
    c=d['lease']['storeCounters']; print(' store counters per job: WAL %.0f B, rows written %.1f, txns %.3f'%(c['walBytes']/d['jobs'],c['rowsWritten']/d['jobs'],c['transactions']/d['jobs']))
