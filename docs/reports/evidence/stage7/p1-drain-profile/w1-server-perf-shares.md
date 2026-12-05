PostgresMain inclusive = 95.16
| Item | Share of backend CPU |
|---|---:|
| PL/pgSQL calls (plpgsql_call_handler) | 63.7% |
| SPI statements (SPI_execute_plan_with_paramlist) | 53.3% |
| InitPlans / scalar subqueries (ExecSetParamPlan) | 22.1% |
| Plan cache get/validate/plan (GetCachedPlan) | 7.2% |
|   of which planner | 4.2% |
| Executor start (standard_ExecutorStart) | 11.8% |
| CHECK constraints (ExecConstraints) | 12.3% |
| Node-tree reads (stringToNode) | 6.4% |
| Index inserts (ExecInsertIndexTuples) | 4.6% |
| Index scans (index_getnext_slot) | 5.0% |
| Commit (CommitTransactionCommand) | 8.0% |
|   of which deferred triggers | 5.0% |
| Heap update (heap_update) | 0.6% |
| Heap insert (heap_insert) | 1.0% |
| JSON build (jsonb_build_object) | 1.4% |
| Parse/analyze (pg_analyze_and_rewrite*) | 0.9% |
| Network send (__sys_sendto) | 5.0% |
| Network read (secure_read) | 2.3% |
| WAL flush (XLogFlush) | 1.3% |
| WAL write/fsync (XLogWrite) | 0.0% |
| pg_relation_size | 5.5% |
| Buffer reads (StartReadBuffer) | 1.7% |
| Lock acquire (LockAcquireExtended) | 1.0% |
| pg_notify / async (Async_Notify) | 0.0% |
| Page faults (asm_exc_page_fault) | 0.8% |
