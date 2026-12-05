import json,sys
r=sys.argv[1]; d=json.load(open(r+'/result.json')); prog=dict((a,b) for a,b in d['progress'])
j0=max([v for k,v in prog.items() if k<=2] or [0]); jobs=d['jobs']-j0
def load(p):
    T={};F={}
    for l in open(p):
        x=l.rstrip('\n').split('|')
        if len(x)<6: continue
        (T if x[0]=='T' else F)[x[1]]=[float(v) for v in x[2:6]]
    return T,F
Tb,Fb=load(r+'/stats-before.txt'); Ta,Fa=load(r+'/stats-after.txt')
print('jobs in diff',jobs)
print('table rows per job (ins upd del hot_upd):')
for t in sorted(Ta,key=lambda t:-(Ta[t][0]-Tb.get(t,[0]*4)[0]+Ta[t][1]-Tb.get(t,[0]*4)[1])):
    dd=[(a-b)/jobs for a,b in zip(Ta[t],Tb.get(t,[0]*4))]
    if sum(dd[:3])>0.01: print('  %-28s ins %.2f upd %.2f del %.2f hot %.2f'%(t,*dd))
print('functions: calls, self ms/job (us), per call self (ms)')
rows=[]
for f in Fa:
    b=Fb.get(f,[0]*4); calls=Fa[f][0]-b[0]; selfms=Fa[f][2]-b[2]; tot=Fa[f][1]-b[1]
    if calls>0: rows.append((selfms,f,calls,tot))
rows.sort(reverse=True); S=sum(x[0] for x in rows)
for selfms,f,calls,tot in rows[:16]: print('  %-34s calls %6d  self %7.0f ms  = %5.0f us/job  (%.3f ms/call)'%(f,calls,selfms,selfms*1000/jobs,selfms/calls))
print('  sum self = %.0f us/job'%(S*1000/jobs))
