PostgresMain inclusive = 95.93
| Item | Share of backend CPU |
|---|---:|
| PL/pgSQL calls (plpgsql_call_handler) | 85.4% |
| SPI statements (SPI_execute_plan_with_paramlist) | 74.6% |
| InitPlans / scalar subqueries (ExecSetParamPlan) | 40.7% |
| Plan cache get/validate/plan (GetCachedPlan) | 2.6% |
|   of which planner | 1.1% |
| Executor start (standard_ExecutorStart) | 8.5% |
| CHECK constraints (ExecConstraints) | 13.0% |
| Node-tree reads (stringToNode) | 6.2% |
| Index inserts (ExecInsertIndexTuples) | 15.3% |
| Index scans (index_getnext_slot) | 7.5% |
| Commit (CommitTransactionCommand) | 5.0% |
|   of which deferred triggers | 3.7% |
| Heap update (heap_update) | 3.7% |
| Heap insert (heap_insert) | 1.4% |
| JSON build (jsonb_build_object) | 4.8% |
| Parse/analyze (pg_analyze_and_rewrite*) | 0.2% |
| Network send (__sys_sendto) | 2.4% |
| Network read (secure_read) | 0.7% |
| WAL flush (XLogFlush) | 0.6% |
| WAL write/fsync (XLogWrite) | 0.0% |
| pg_relation_size | 3.0% |
| Buffer reads (StartReadBuffer) | 3.5% |
| Lock acquire (LockAcquireExtended) | 1.1% |
| pg_notify / async (Async_Notify) | 0.0% |
| Page faults (asm_exc_page_fault) | 1.1% |
