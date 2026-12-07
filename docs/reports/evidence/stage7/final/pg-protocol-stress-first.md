# PostgreSQL protocol stress on the initial Phase 5 candidate

- Time: 7 December 2026, 20:00–20:01 UTC.
- Source: `4675b929` runtime, Npgsql 10.0.3, PostgreSQL 18. Terra 6.1 ran the Debug stress test on a disposable store.
- Command: `RUNWICK_DESYNC_SECONDS=60 eng/conformance.sh --rerun postgres Runwick.Postgres.Tests 'FullyQualifiedName~ProtocolDesyncStressTests.Work_pool_never_desyncs_under_adds_reads_slot_churn_and_cancellations'`
- Result: zero passed, one failed. Successful operations reported by the stress test were 16,271 adds, 2,345 reads, 189 churn loops and 808 work loops.

```text
churn: System.Exception: Received unexpected backend message DataRow. Please file a bug.
   at Npgsql.Internal.NpgsqlConnector.UnexpectedMessageReceived(BackendMessageCode received)
   at Npgsql.NpgsqlDataReader.NextResult(Boolean async, Boolean isConsuming, CancellationToken cancellationToken)
   at Npgsql.NpgsqlCommand.ExecuteReader(Boolean async, CommandBehavior behavior, CancellationToken cancellationToken)
   at ProtocolDesyncStressTests.Churn in ProtocolDesyncStressTests.cs:line 119
```

The failing batch was synthetic and borrowed a connection from Runwick's work pool. The conformance report treats the opt-in stress test as an untagged result, so its aggregate table alone does not reflect this failure.
