import json,sys,collections,re
d=json.load(open(sys.argv[1]+'/trace.speedscope.json')); fr=[f['name'] for f in d['shared']['frames']]
IDLE=('LowLevelLifoSemaphore.WaitForSignal','WaitHandle.WaitOneNoCheck','Monitor.Wait(','LowLevelLifoSemaphore.WaitNative','Thread.Sleep','SleepInternal','Thread.<PollGC>','Interop+Sys.Poll','WaitForSingleObject')
def isidle(n): return any(n.startswith(i) or i in n for i in IDLE)
CATS=[
('GC suspension (thread caught at a GC safepoint)',[r'PollGC']),
('Thread pool spin, idle workers, lock contention',[r'LowLevelLifoSemaphore|WorkerThreadStart|MaybeAddWorkingWorker|LowLevelSpinWaiter|Monitor\.Enter|Lock\.TryEnterSlow|SpinWait|ThreadPoolWorkQueue|SetEvent|ReleaseSemaphore']),
('Npgsql socket read/write and connector',[r'Npgsql.*(Read|Write|Flush|Socket|Connector|Buffer)|Interop\+Sys\.(Send|Recv)|NetworkStream|Sockets']),
('Npgsql command/batch/params',[r'Npgsql']),
('Payload encode, fingerprint, digest, JSON',[r'CanonicalEncoder|Fingerprint|IncrementalHash|Digest|HashProvider|Utf8Json|JsonSerializer|JsonNode|Json|Guid\.Create|RandomNumber|Crypto']),
('Runwick PostgreSQL store code',[r'Runwick\.Postgres|PgStore|PgRunner|ReceiptCodec']),
('Runwick worker (claim loop, settlement, lanes)',[r'PoolCoordinator|CompletionCoordinator|WorkerEngine|Runwick\.Worker|Runwick!']),
('Unknown native / runtime frames (no managed symbol)',[r'^\?!\?$']),
('Bench harness, metrics, file reads',[r'Workloads|Bench|LoadJob|Metrics|LatencyReservoir|Phase|CpuUsage|FStat|Interop\+Sys\.(Open|PRead)|OSFileStream|EventPipe|Diagnostics']),
]
tot=collections.Counter(); idle=0; leaf=collections.Counter(); cat=collections.Counter(); span=0
for p in d['profiles']:
    st=[]; last=None
    for e in p['events']:
        t=e['at']
        if last is not None and st:
            dt=t-last; names=[fr[i] for i in st]; mk=names[-1] in ('UNMANAGED_CODE_TIME','CPU_TIME'); lf=names[-2] if mk and len(names)>1 else names[-1]; unm=names[-1]=='UNMANAGED_CODE_TIME'; names=names[:-1] if mk else names
            if unm or (False and any(x in lf or x in ' '.join(names[-4:]) for x in ('LowLevelLifoSemaphore','WorkerThreadStart','EventLoop','WaitHandle','Monitor.Wait','TimerThread','Sleep','PollForValues','CollectWorker')) or len(names)<=3): idle+=dt
            else:
                leaf[('[native] ' if unm else '')+lf]+=dt; c='Other / unknown native frames'
                for n in reversed(names):
                    hit=[cn for cn,res in CATS if any(re.search(r,n) for r in res)]
                    if hit: c=hit[0]; break
                cat[c]+=dt
        last=t
        if e['type']=='O': st.append(e['frame'])
        else:
            if st: st.pop()
    span=max(span,p['endValue']-p['startValue']) if 'endValue' in p else span
act=sum(cat.values())
print('profile span ms',span,' active (non-wait) thread ms',round(act),' idle/wait thread ms',round(idle))
res=json.load(open(sys.argv[1]+'/result.json')); jobs=res['completionsPerSec']*span/1000
print('jobs in profile span ~%.0f'%jobs)
print('category | ms | share | us per job')
for c,v in cat.most_common(): print('%s | %.0f | %.1f%% | %.0f'%(c,v,100*v/act,v*1000/jobs))
print('total active us/job %.0f'%(act*1000/jobs))
print('--- top leaf frames (active)')
for n,v in leaf.most_common(25): print('%.0f ms  %.1f%%  %s'%(v,100*v/act,n[:110]))
json.dump({'span':span,'active':act,'idle':idle,'cat':cat},open(sys.argv[1]+'/client-cats.json','w'))
