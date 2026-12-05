PostgresMain inclusive = 95.69
| Item | Share of backend CPU |
|---|---:|
| PL/pgSQL calls (plpgsql_call_handler) | 79.7% |
| SPI statements (SPI_execute_plan_with_paramlist) | 67.6% |
| InitPlans / scalar subqueries (ExecSetParamPlan) | 34.3% |
| Plan cache get/validate/plan (GetCachedPlan) | 5.4% |
|   of which planner | 2.7% |
| Executor start (standard_ExecutorStart) | 9.8% |
| CHECK constraints (ExecConstraints) | 12.5% |
| Node-tree reads (stringToNode) | 6.2% |
| Index inserts (ExecInsertIndexTuples) | 11.4% |
| Index scans (index_getnext_slot) | 7.2% |
| Commit (CommitTransactionCommand) | 6.1% |
|   of which deferred triggers | 4.6% |
| Heap update (heap_update) | 2.8% |
| Heap insert (heap_insert) | 1.3% |
| JSON build (jsonb_build_object) | 3.7% |
| Parse/analyze (pg_analyze_and_rewrite*) | 0.6% |
| Network send (__sys_sendto) | 3.6% |
| Network read (secure_read) | 1.4% |
| WAL flush (XLogFlush) | 0.6% |
| WAL write/fsync (XLogWrite) | 0.0% |
| pg_relation_size | 3.0% |
| Buffer reads (StartReadBuffer) | 2.9% |
| Lock acquire (LockAcquireExtended) | 0.9% |
| pg_notify / async (Async_Notify) | 0.0% |
| Page faults (asm_exc_page_fault) | 1.2% |
