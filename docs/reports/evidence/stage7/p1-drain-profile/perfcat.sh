#!/usr/bin/env bash
# usage: perfcat.sh <perf.data> -> inclusive shares for named postgres functions
d=$1
perf report -i $d --children --sort sym -g none --stdio 2>/dev/null | grep -v '^#' | grep -v '^$' | grep -v '\[\.\] 0x' > ${d%.data}-children.txt
perf report -i $d --no-children --sort dso -g none --stdio 2>/dev/null | grep -v '^#' | grep -v '^$' | head -5 > ${d%.data}-dso.txt
perf report -i $d --no-children --sort sym -g none --stdio 2>/dev/null | grep -v '^#' | grep -v '^$' | head -40 > ${d%.data}-self-top.txt
python3 - "$d" <<'P'
import sys,re
d=sys.argv[1]; rows={}
for l in open(d[:-5]+'-children.txt'):
    p=l.split()
    if len(p)>=4: rows[p[3]]=max(rows.get(p[3],(0,0)),(float(p[0].rstrip('%')),float(p[1].rstrip('%'))))
tot=rows.get('PostgresMain',(0,0))[0]
cats=[('PL/pgSQL calls (plpgsql_call_handler)',['plpgsql_call_handler']),
('SPI statements (SPI_execute_plan_with_paramlist)',['SPI_execute_plan_with_paramlist']),
('InitPlans / scalar subqueries (ExecSetParamPlan)',['ExecSetParamPlan']),
('Plan cache get/validate/plan (GetCachedPlan)',['GetCachedPlan']),
('  of which planner',['pg_plan_queries']),
('Executor start (standard_ExecutorStart)',['standard_ExecutorStart']),
('CHECK constraints (ExecConstraints)',['ExecConstraints']),
('Node-tree reads (stringToNode)',['stringToNode']),
('Index inserts (ExecInsertIndexTuples)',['ExecInsertIndexTuples']),
('Index scans (index_getnext_slot)',['index_getnext_slot']),
('Commit (CommitTransactionCommand)',['CommitTransactionCommand']),
('  of which deferred triggers',['AfterTriggerFireDeferred']),
('Heap update (heap_update)',['heap_update']),
('Heap insert (heap_insert)',['heap_insert']),
('JSON build (jsonb_build_object)',['jsonb_build_object']),
('Parse/analyze (pg_analyze_and_rewrite*)',['pg_analyze_and_rewrite_withcb','pg_analyze_and_rewrite_fixedparams','pg_analyze_and_rewrite_varparams']),
('Network send (__sys_sendto)',['__sys_sendto']),
('Network read (secure_read)',['secure_read']),
('WAL flush (XLogFlush)',['XLogFlush']),
('WAL write/fsync (XLogWrite)',['XLogWrite']),
('pg_relation_size',['pg_relation_size']),
('Buffer reads (StartReadBuffer)',['StartReadBuffer']),
('Lock acquire (LockAcquireExtended)',['LockAcquireExtended']),
('pg_notify / async (Async_Notify)',['Async_Notify','pg_notify']),
('Page faults (asm_exc_page_fault)',['asm_exc_page_fault'])]
print('PostgresMain inclusive =',tot)
print('| Item | Share of backend CPU |\n|---|---:|')
for name,syms in cats:
    v=sum(rows.get(s,(0,0))[0] for s in syms)
    print('| %s | %.1f%% |'%(name,v))
P
