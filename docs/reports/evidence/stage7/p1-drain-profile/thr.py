import sys,collections
r=sys.argv[1]
def rd(p):
    d={}
    for i,l in enumerate(open(p)):
        x=l.split()
        if len(x)==3: d[i]=(x[0],int(x[1]),int(x[2]))
    return d
# threads are listed in the same /proc/task order; match by index+name is fragile, so use name+rank
def agg(p):
    c=collections.defaultdict(lambda:[0,0,0])
    for l in open(p):
        x=l.split()
        if len(x)==3: c[x[0]][0]+=int(x[1]); c[x[0]][1]+=int(x[2]); c[x[0]][2]+=1
    return c
a=agg(r+'/threads-before.txt'); b=agg(r+'/threads-after.txt')
wt=float(open(r+'/win-end').read())-float(open(r+'/win-start').read())
tot=0
rows=[]
for k in b:
    du=(b[k][0]-a.get(k,[0,0,0])[0])/100; ds=(b[k][1]-a.get(k,[0,0,0])[1])/100
    rows.append((du+ds,k,du,ds,b[k][2])); tot+=du+ds
for t,k,du,ds,n in sorted(rows,reverse=True)[:8]: print('  %-28s threads %2d  cpu %.2f s (user %.2f sys %.2f) = %.2f cores'%(k,n,t,du,ds,t/wt))
print('  total %.2f s over %.1f s = %.2f cores'%(tot,wt,tot/wt))
