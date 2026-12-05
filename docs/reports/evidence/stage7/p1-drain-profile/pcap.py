import struct,sys,collections,re,statistics
pc=sys.argv[1]; log=sys.argv[2]   # bench.log for PHASE
ph={}
for l in open(log):
    m=re.match(r'@@PHASE (\S+) (\d+)',l)
    if m: ph[m.group(1)]=int(m.group(2))/1000
w0=ph['timed-start']+2; w1=w0+ (float(sys.argv[3]) if len(sys.argv)>3 else 10)
f=open(pc,'rb').read()
magic=struct.unpack('<I',f[:4])[0]; nano= magic==0xa1b23c4d
pos=24; pk_list=[]
while pos+16<=len(f):
    ts,tu,cl,ol=struct.unpack('<IIII',f[pos:pos+16]); pos+=16
    pk=f[pos:pos+cl]; pos+=cl
    if len(pk)<54 or pk[14+9]!=6: continue
    ihl=(pk[14]&15)*4
    sp,dp,seq=struct.unpack('>HHI',pk[14+ihl:14+ihl+8]); doff=(pk[14+ihl+12]>>4)*4
    pl=pk[14+ihl+doff:]
    if pl: pk_list.append((ts+tu/(1e9 if nano else 1e6),sp,dp,seq,pl))
conn=collections.defaultdict(lambda:{'c':{}, 's':{}})
for t,sp,dp,seq,pl in pk_list:
    if dp==55499: conn[sp]['c'][seq]=(t,pl)
    elif sp==55499: conn[dp]['s'][seq]=(t,pl)
stmts={}   # (port,name)->sql
rts=[]     # (t_start,t_end_firstreply,t_end_lastreply, [stmt sql], bytes_c, bytes_s)
msgsz=collections.Counter()
for port,c in conn.items():
    cs=[c['c'][k] for k in sorted(c['c'])]; ss=[c['s'][k] for k in sorted(c['s'])]
    # parse client messages with timestamps: build stream with per-byte time
    buf=bytearray(); times=[]
    for t,p in cs:
        buf+=p; times+= [t]*len(p)
    i=0; msgs=[]
    while i+5<=len(buf):
        ty=chr(buf[i]); ln=struct.unpack('>I',buf[i+1:i+5])[0]
        if ty not in 'PBEDSCQXHdcfFp' or ln<4 or i+1+ln>len(buf): i+=1; continue
        msgs.append((times[i],ty,bytes(buf[i+5:i+1+ln]),1+ln)); i+=1+ln
    # group client msgs into bursts ending in S or (Q COMMIT)/(Q BEGIN alone)
    srv=[(t,len(p)) for t,p in ss]
    cur=[]
    for m in msgs:
        cur.append(m)
        ty=m[1]
        if ty=='P':
            parts=m[2].split(b'\0',2)
            if len(parts)>=2: stmts[(port,parts[0])]=re.sub(r'\s+',' ',parts[1].decode('utf8','replace'))
        if ty=='S' or (ty=='Q' and not m[2].startswith(b'BEGIN')):
            # a flush point: sync or simple query
            ts0=cur[0][0]; ts1=cur[-1][0]
            names=[]
            for t,ty2,b,n in cur:
                if ty2=='B':
                    pn=b.split(b'\0',2); names.append(stmts.get((port,pn[1]),'?'+pn[1].decode()))
                elif ty2=='Q': names.append('Q:'+b[:-1].decode()[:40])
                elif ty2=='P':
                    names.append('P:'+stmts.get((port,b.split(b'\0',2)[0]),'?')[:60])
            nbytes=sum(n for *_,n in cur)
            # first server packet after ts1 and its last before next burst start (approx: next burst start unknown yet) store
            rts.append([ts0,ts1,names,nbytes,port]); cur=[]
    # attach server replies: first srv pkt after ts1; sum bytes until the next burst's ts0
    pr=[r for r in rts if r[4]==port]
    for k,r in enumerate(pr):
        nxt=pr[k+1][0] if k+1<len(pr) else 1e18
        reps=[(t,n) for t,n in srv if t>=r[1] and t<nxt]
        r.append(reps[0][0] if reps else None); r.append(reps[-1][0] if reps else None); r.append(sum(n for t,n in reps))
sel=[r for r in rts if w0<=r[0]<w1 and r[5]]
print('window',w1-w0,'s; round trips',len(sel),'per s',round(len(sel)/(w1-w0),1))
def key(r):
    nm=[re.sub(r'\$\d+','$',n) for n in r[2]]
    out=[]
    for n in nm:
        m=re.search(r'FROM runwick\.(\w+)\(|SELECT \* FROM runwick\.(\w+)|runwick\.(\w+)\(',n)
        out.append(n[:25] if n.startswith('Q:') else (m.group(1) or m.group(2) or m.group(3)) if m else n[:50])
    return ' + '.join(out)
by=collections.defaultdict(list)
for r in sel: by[key(r)].append(r)
print('%-60s %6s %9s %9s %9s %8s %8s'%('round trip content','count','lat_ms','last_ms','c_bytes','s_bytes','per_s'))
for k,v in sorted(by.items(),key=lambda x:-len(x[1])):
    lat=[(r[5]-r[1])*1000 for r in v]; last=[(r[6]-r[1])*1000 for r in v]
    print('%-60s %6d %9.2f %9.2f %9.0f %8.0f %8.1f'%(k[:60],len(v),statistics.mean(lat),statistics.mean(last),statistics.mean(r[3] for r in v),statistics.mean(r[7] for r in v),len(v)/(w1-w0)))
# distinct statements seen
allst=collections.Counter(stmts.values())
print('--- statements parsed ---')
for s,n in allst.most_common(): print(n,s[:300])
# --- transaction intervals (batch burst + its COMMIT), union per kind
def kind(r):
    j=' '.join(r[2])
    if 'reserve_and_begin' in j or 'rw_claim' in j: return 'claim'
    if 'finish_many' in j or 'finish_v3' in j: return 'finish'
    if 'dispatch' in j: return 'dispatch'
    return None
byconn=collections.defaultdict(list)
for r in rts:
    if r[5]: byconn[r[4]].append(r)
iv=collections.defaultdict(list)
for port,lst in byconn.items():
    lst.sort(key=lambda r:r[0])
    for k,r in enumerate(lst):
        kd=kind(r)
        if kd and k+1<len(lst) and lst[k+1][2] and lst[k+1][2][0]=='Q:COMMIT':
            c=lst[k+1]; iv[kd].append((r[0],c[6],r[1],r[6],c[0],c[6]))
def union(ints,a,b):
    ints=sorted((max(x,a),min(y,b)) for x,y in ints if y>a and x<b)
    tot=0;cur=None
    for x,y in ints:
        if cur is None or x>cur[1]:
            if cur: tot+=cur[1]-cur[0]
            cur=[x,y]
        else: cur[1]=max(cur[1],y)
    if cur: tot+=cur[1]-cur[0]
    return tot
print('--- transaction intervals in window (batch send -> COMMIT reply), union over connections')
for kd,v in iv.items():
    ins=[x for x in v if w0<=x[0]<w1]
    if not ins: continue
    ms=[(x[1]-x[0])*1000 for x in ins]
    # decompose: send->batch reply, batch reply->commit send (client gap), commit rt
    batch=[(x[3]-x[0])*1000 for x in ins]; gap=[(x[4]-x[3])*1000 for x in ins]; com=[(x[5]-x[4])*1000 for x in ins]
    print('%-9s txns %5d  mean %.2f ms (batch call %.2f, client gap %.2f, commit %.2f)  busy fraction (>=1 in flight) %.2f  mean concurrent %.2f  txn/s %.1f'%(kd,len(ins),statistics.mean(ms),statistics.mean(batch),statistics.mean(gap),statistics.mean(com),union([(x[0],x[1]) for x in ins],w0,w1)/(w1-w0),sum(ms)/1000/(w1-w0),len(ins)/(w1-w0)))
# all-claims-and-finishes idle: time with no txn at all
allv=[(x[0],x[1]) for kd in ('claim','finish') for x in iv.get(kd,[])]
print('fraction of window with no claim/finish txn in flight: %.2f'%(1-union(allv,w0,w1)/(w1-w0)))
