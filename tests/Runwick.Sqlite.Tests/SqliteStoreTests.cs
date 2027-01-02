using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Internal;
using Runwick.Protocol;
using Runwick.ReferenceModel;
using Runwick.Sqlite.Migrations;
using Runwick.Sqlite.Store;

namespace Runwick.Sqlite.Tests;

/// <summary>The process-wide test seams (version, mountinfo, parameter limit, migration text) are set by these tests only.</summary>
[CollectionDefinition(nameof(SqliteSeams), DisableParallelization = true)]
public sealed class SqliteSeams;

/// <summary>SQLite-only cases of 20 §12 (SQL-02, 06, 08, 09, 10, 12).</summary>
[Trait("Category", "Contract")]
[Trait("Item", "SP-019")]
[Collection(nameof(SqliteSeams))]
public sealed class SqliteStoreTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(DriverFixture F, TestClient C)> OpenAsync(string name)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        return (f, c);
    }

    static SqliteConnection Raw(DriverFixture f)
    {
        var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False");
        conn.Open();
        return conn;
    }

    static string Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    // ------------------------------------------------------------------ SQL-06 connection profile and topology

    [Fact]
    [Trait("Case", "SQL-06")]
    public async Task Every_driver_connection_reads_back_the_profile()
    {
        var (f, c) = await OpenAsync("sql06a");
        await using var _ = f;
        var executor = c.Services.GetRequiredService<SqExecutor>();
        string[] Pragmas(SqliteConnection conn) =>
            [Scalar(conn, "PRAGMA journal_mode"), Scalar(conn, "PRAGMA synchronous"), Scalar(conn, "PRAGMA foreign_keys"),
             Scalar(conn, "PRAGMA trusted_schema"), Scalar(conn, "PRAGMA journal_size_limit")];
        Assert.Equal(["wal", "2", "1", "0", "67108864"], await executor.WriteAsync(SqLane.Background, Pragmas, Ct));
        Assert.Equal(["wal", "2", "1", "0", "67108864"], await executor.ReadAsync(Pragmas, Ct));
        Assert.Equal("2000", await executor.WriteAsync(SqLane.Background, conn => Scalar(conn, "PRAGMA busy_timeout"), Ct));
    }

    [Fact]
    public async Task Normal_profile_is_used_for_receipts_runtime_connections_and_staging()
    {
        await using var f = await DriverFixture.StartAsync("normal_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var full = await f.OpenClient(configure: r => TestJobs.Register(r));
        var fullReceipt = await full.Dispatcher.DispatchAsync(new PingJob("full"), cancellationToken: Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFaultInjector>(f.Faults);
        services.AddRunwick(r =>
        {
            r.Application(f.Application);
            r.UseSqlite($"Data Source={f.SqlitePath}", o => o.Persistence = SqlitePersistence.Normal);
            TestJobs.Register(r);
        });
        await using var provider = services.BuildServiceProvider();

        var dispatcher = provider.GetRequiredService<IJobDispatcher>();
        var receipt = await dispatcher.DispatchAsync(new PingJob("normal"), cancellationToken: Ct);
        Assert.Equal(AcknowledgementProfiles.SqliteWalNormal, receipt.ConfirmedAcknowledgementProfile);

        var normal = provider.GetRequiredService<IPreparedJobDispatcher>();
        Assert.Equal(fullReceipt, (await normal.ResolveAsync(fullReceipt.OperationId, Ct)).Receipt);

        var pending = normal.Prepare(new PingJob("lost normal reply"));
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(pending.OperationId.Value));
        await Assert.ThrowsAsync<DispatchOutcomeUnknownException>(() => normal.DispatchAsync(pending, Ct));
        var resolved = (await full.Prepared.ResolveAsync(pending.OperationId, Ct)).Receipt!;
        Assert.Equal(AcknowledgementProfiles.SqliteWalNormal, resolved.ConfirmedAcknowledgementProfile);
        Assert.Equal(resolved, await full.Prepared.DispatchAsync(pending, Ct));

        var batch = normal.PrepareMany([new BatchDispatchItem(new PingJob("batch normal"))]);
        var batchReceipt = await normal.DispatchAsync(batch, Ct);
        var resolvedBatch = (await full.Prepared.ResolveAsync(batch.OperationId, Ct)).BatchReceipt!;
        var replayedBatch = await full.Prepared.DispatchAsync(batch, Ct);
        foreach (var reply in new[] { batchReceipt, resolvedBatch, replayedBatch })
        {
            Assert.Equal(AcknowledgementProfiles.SqliteWalNormal, reply.ConfirmedAcknowledgementProfile);
            Assert.Equal(batchReceipt.Items[0].Receipt, Assert.Single(reply.Items).Receipt);
        }

        var store = provider.GetRequiredService<SqliteStore>();
        Assert.Equal("normal", store.EngineFacts["synchronous"]);
        string? ReadSync(SqliteConnection conn) => Scalar(conn, "PRAGMA synchronous");
        Assert.Equal("1", await store.Executor.ReadAsync(ReadSync, Ct));
        Assert.Equal("1", await store.Executor.WriteAsync(SqLane.Background, ReadSync, Ct));

        using var business = Raw(f);
        Scalar(business, "PRAGMA foreign_keys = ON");
        var staging = provider.GetRequiredService<ISqliteJobDispatcher>();
        Scalar(business, "PRAGMA synchronous = OFF");
        using (var tx = business.BeginTransaction(deferred: false))
        {
            var ex = await Assert.ThrowsAsync<TransactionValidationException>(
                () => staging.StageAsync(new PingJob("off"), tx, cancellationToken: Ct));
            Assert.Equal(RunwickErrorCodes.TransactionProfileMismatch, ex.Code);
            tx.Rollback();
        }

        Scalar(business, "PRAGMA synchronous = NORMAL");
        DispatchOperationId stagedId;
        using (var tx = business.BeginTransaction(deferred: false))
        {
            var staged = await staging.StageAsync(new PingJob("staged normal"), tx, cancellationToken: Ct);
            Assert.Equal(DispatchDisposition.Created, staged.Disposition);
            stagedId = staged.OperationId;
            tx.Commit();
        }

        var resolvedStaged = (await full.Prepared.ResolveAsync(stagedId, Ct)).Receipt!;
        Assert.Equal(AcknowledgementProfiles.SqliteWalNormal, resolvedStaged.ConfirmedAcknowledgementProfile);
        Assert.Equal(5, await f.CountAsync("SELECT count(*) FROM runwick_jobs"));
    }

    [Fact]
    [Trait("Case", "SQL-06")]
    public async Task A_file_switched_to_rollback_journal_fails_startup_with_store_profile_mismatch()
    {
        await using var f = await DriverFixture.StartAsync("sql06b_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        using (var conn = Raw(f))
        {
            Assert.Equal("delete", Scalar(conn, "PRAGMA journal_mode = DELETE"));
        }

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => f.OpenClient(configure: r => TestJobs.Register(r)));
        Assert.Contains("store_profile_mismatch", ex.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Case", "SQL-06")]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=")]
    [InlineData("Data Source=x.db;Mode=Memory")]
    [InlineData("Data Source=x.db;Mode=ReadOnly")]
    [InlineData("Data Source=x.db;Cache=Shared")]
    [InlineData("Data Source=x.db;Foreign Keys=False")]
    public void Semantics_changing_connection_strings_are_refused_with_invalid_policy(string cs)
    {
        var ex = Assert.Throws<SqProfileException>(() => SqFile.Normalize(cs, SqliteOpenMode.ReadWrite));
        Assert.Equal("invalid_policy", ex.Code);
    }

    [Fact]
    [Trait("Case", "SQL-06")]
    public async Task UseSqlite_reports_a_refused_connection_string_as_a_configuration_error()
    {
        var services = new ServiceCollection();
        services.AddRunwick(r =>
        {
            r.Application("cfg");
            TestJobs.Register(r);
            r.UseSqlite("Data Source=x.db;Cache=Shared");
        });
        await using var provider = services.BuildServiceProvider();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.GetRequiredService<Hosting.RunwickRuntime>().EnsureReadyAsync(Ct));
        Assert.Contains("invalid_policy", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Case", "SQL-06")]
    public void An_nfs_mount_is_refused_and_an_unknown_one_is_unverified()
    {
        const string MountInfo = """
            22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw
            40 22 0:35 / /mnt/share rw,relatime shared:20 - nfs4 server:/export rw,vers=4.2
            41 22 0:36 / /mnt/odd rw,relatime shared:21 - weirdfs none rw
            """;
        Assert.Equal("nfs4", SqFile.FileSystemOf(MountInfo, "/mnt/share/data/runwick.db"));
        Assert.Equal("ext4", SqFile.FileSystemOf(MountInfo, "/var/lib/runwick.db"));
        SqFile.MountInfoOverride = () => MountInfo;
        try
        {
            Assert.Equal("topology_unsupported", Assert.Throws<SqProfileException>(() => SqFile.CheckTopology("/mnt/share/data/runwick.db")).Code);
            Assert.Equal("unverified", SqFile.CheckTopology("/mnt/odd/runwick.db"));
            Assert.Equal("local", SqFile.CheckTopology("/var/lib/runwick.db"));
        }
        finally
        {
            SqFile.MountInfoOverride = null;
        }
    }

    // ------------------------------------------------------------------ SQL-08 engine

    [Fact]
    [Trait("Case", "SQL-08")]
    public async Task Describe_reports_the_bundled_engine_and_an_old_engine_is_refused()
    {
        var (f, c) = await OpenAsync("sql08");
        await using var _ = f;
        var store = c.Services.GetRequiredService<SqliteStore>();
        await store.DescribeAsync(c.Application, Ct);
        var version = Version.Parse(store.EngineFacts["sqlite_version"]);
        Assert.True(version >= new Version(3, 38, 0), $"bundled SQLite {version}");
        Assert.NotEmpty(store.EngineFacts["sqlite_source_id"]);
        TestContext.Current.SendDiagnosticMessage($"bundled SQLite {version} ({store.EngineFacts["sqlite_source_id"]})");

        // Native assets for both release targets ship with the build (linux-x64 loads here; win-x64 is checked as present).
        var bin = AppContext.BaseDirectory;
        Assert.True(File.Exists(Path.Combine(bin, "runtimes", "linux-x64", "native", "libe_sqlite3.so")));
        Assert.True(File.Exists(Path.Combine(bin, "runtimes", "win-x64", "native", "e_sqlite3.dll")));

        SqFile.VersionOverride = _ => "3.37.2";
        try
        {
            var ex = await Assert.ThrowsAsync<StoreIncompatibleException>(() => store.DescribeAsync(c.Application, Ct));
            Assert.Contains("engine_version_unsupported", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            SqFile.VersionOverride = null;
        }
    }

    // ------------------------------------------------------------------ SQL-09 encoding

    [Fact]
    [Trait("Case", "SQL-09")]
    public void Blob_order_is_uuid_order_and_text_order_is_utf8_byte_order()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE t (u BLOB, s TEXT) STRICT";
            create.ExecuteNonQuery();
        }

        var guids = Enumerable.Range(0, 500).Select(_ => Guid.NewGuid()).Concat([Guid.Empty, Guid.AllBitsSet, Guid.CreateVersion7()]).ToList();
        string[] texts = ["a", "B", "é", "z", "ÿ", "Ā", "😀", "￿", "", "aa"];
        foreach (var (g, i) in guids.Select((g, i) => (g, i)))
        {
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO t VALUES (@u, @s)";
            insert.Parameters.AddWithValue("@u", SqUuid.Bytes(g));
            insert.Parameters.AddWithValue("@s", texts[i % texts.Length]);
            insert.ExecuteNonQuery();
        }

        var byBlob = new List<Guid>();
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT u FROM t ORDER BY u";
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                byBlob.Add(SqUuid.Read((byte[])r.GetValue(0)));
            }
        }

        Assert.Equal(guids.Order(UuidOrder.Instance), byBlob);

        var byText = new List<string>();
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT DISTINCT s FROM t ORDER BY s";
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                byText.Add(r.GetString(0));
            }
        }

        Assert.Equal(texts.Order(Utf8Order.Instance), byText);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1000), SqTime.Floor(DateTimeOffset.FromUnixTimeMilliseconds(1000).AddTicks(9_999)));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1001), SqTime.Ceil(DateTimeOffset.FromUnixTimeMilliseconds(1000).AddTicks(1)));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1000), SqTime.Ceil(DateTimeOffset.FromUnixTimeMilliseconds(1000)));
    }

    [Fact]
    [Trait("Case", "SQL-09")]
    public async Task A_fence_at_long_max_value_is_counter_overflow_and_writes_nothing()
    {
        var (f, c) = await OpenAsync("sql09");
        await using var _ = f;
        var job = (await c.Dispatcher.DispatchAsync(new ResourceJob("a", "r"), cancellationToken: Ct)).JobId.Value;
        using (var conn = Raw(f))
        {
            Assert.Equal("1", Scalar(conn, "UPDATE runwick_concurrency_scopes SET fencing_counter = 9223372036854775807 WHERE fencing_enabled = 1; SELECT changes();"));
        }

        var before = await f.ReadCommittedSnapshot();
        var reply = await c.ReserveAsync();
        Assert.Equal(StoreStatus.InvariantFault, reply.Status);
        Assert.Equal("counter_overflow", reply.Error!.Code);
        var after = await f.ReadCommittedSnapshot();
        Assert.Empty(before.DiffTables(after));
        Assert.Equal("pending", after.Model.Job(job).State);
    }

    // ------------------------------------------------------------------ USG-05 upgrade 1 -> 4 (attempt usage, worker detail, job names)

    [Fact]
    [Trait("Case", "USG-05")]
    public async Task A_revision_1_store_migrates_to_the_current_revision_and_its_old_attempts_read_as_not_recorded()
    {
        var (f, c) = await OpenAsync("usg05");
        await using var _ = f;
        var job = (await c.Dispatcher.DispatchAsync(new PingJob("a"), cancellationToken: Ct)).JobId.Value;
        var lease = Assert.Single((await c.ReserveAndBeginAsync(1)).Value!.Outcomes).Begun!.Lease.Handle;
        Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(lease, AttemptOutcome.Succeeded)).Status);

        // Put the file back to revision 1 exactly as 0001_initial left it: no usage or detail column or name index, no workflow tables, no later ledger rows, manifest 1.
        using (var conn = Raw(f))
        {
            var (manifest, digest) = SqliteMigrator.Manifest(1);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE runwick_jobs DROP COLUMN workflow_steps;
                ALTER TABLE runwick_jobs DROP COLUMN workflow_step_attempt;
                ALTER TABLE runwick_job_attempts DROP COLUMN usage;
                ALTER TABLE runwick_worker_instances DROP COLUMN detail;
                DROP INDEX runwick_jobs_name_list;
                DROP INDEX runwick_job_attempts_errors;
                DROP TABLE runwick_wf_runs;
                DROP TABLE runwick_wf_bindings;
                DROP TABLE runwick_wf_start_commands;
                DROP TABLE runwick_wf_steps;
                DROP TABLE runwick_wf_step_attempts;
                DROP TABLE runwick_wf_waits;
                DROP TABLE runwick_wf_inbox;
                DROP TABLE runwick_wf_attributes;
                DROP TABLE runwick_wf_superseded;
                DROP TABLE runwick_wf_history;
                DROP TABLE runwick_wf_child_jobs;
                DROP TABLE runwick_wf_activations;
                DELETE FROM runwick_schema_migrations WHERE migration_id IN ('0002_attempt_usage', '0003_worker_detail', '0004_stats_indexes', '0005_workflows', '0006_workflow_activity');
                UPDATE runwick_store_metadata SET schema_revision = 1, compatibility_manifest = @m, manifest_digest = @d WHERE singleton_id = 1;
                """;
            cmd.Parameters.AddWithValue("@m", manifest.ToJsonString());
            cmd.Parameters.AddWithValue("@d", digest);
            cmd.ExecuteNonQuery();
        }

        var up = await RunwickSqliteMigrations.MigrateAsync(f.AdminConnectionString, Ct);
        Assert.Equal(6, up.SchemaRevision);
        Assert.Equal(["0002_attempt_usage:expand", "0002_attempt_usage:validate", "0002_attempt_usage:activate",
            "0003_worker_detail:expand", "0003_worker_detail:validate", "0003_worker_detail:activate",
            "0004_stats_indexes:expand", "0004_stats_indexes:validate", "0004_stats_indexes:activate",
            "0005_workflows:expand", "0005_workflows:validate", "0005_workflows:activate",
            "0006_workflow_activity:expand", "0006_workflow_activity:validate", "0006_workflow_activity:activate"], up.AppliedPhases);

        var admin = new Runwick.Management.ManagementCaller(new Runwick.Management.ManagementActor("admin", null, "test"),
            [.. Runwick.Management.ManagementPermissions.All.Select(p => new Runwick.Management.ManagementGrant(p))]);
        var detail = await c.Services.GetRequiredService<Runwick.Management.IManagementSession>().GetJobAsync(admin, job, Ct);
        Assert.Null(Assert.Single(detail!.Attempts).Usage);
    }

    // ------------------------------------------------------------------ SQL-10 migrations

    [Fact]
    [Trait("Case", "SQL-10")]
    public async Task Migration_applies_once_and_refuses_changed_text_and_foreign_tables()
    {
        var dir = Directory.CreateTempSubdirectory("runwick-sqlite-mig-").FullName;
        try
        {
            var cs = $"Data Source={Path.Combine(dir, "a.db")}";
            var first = await RunwickSqliteMigrations.MigrateAsync(cs, Ct);
            Assert.Equal(6, first.SchemaRevision);
            Assert.NotEmpty(first.AppliedPhases);
            var again = await RunwickSqliteMigrations.MigrateAsync(cs, Ct);
            Assert.Equal(first.StoreId, again.StoreId);
            Assert.Empty(again.AppliedPhases);

            SqliteMigrator.SqlOverride = sql => sql + "\n-- changed";
            try
            {
                Assert.Equal("migration_checksum_mismatch",
                    (await Assert.ThrowsAsync<SqliteMigrationException>(() => RunwickSqliteMigrations.MigrateAsync(cs, Ct))).Code);
            }
            finally
            {
                SqliteMigrator.SqlOverride = null;
            }

            // A foreign runwick_ table in an unmigrated file; an outbox source table in the same file is left alone.
            var other = $"Data Source={Path.Combine(dir, "b.db")};Pooling=False";
            using (var conn = new SqliteConnection(other))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE runwick_x (a INTEGER)";
                cmd.ExecuteNonQuery();
            }

            Assert.Equal("schema_not_empty", (await Assert.ThrowsAsync<SqliteMigrationException>(() => RunwickSqliteMigrations.MigrateAsync(other, Ct))).Code);

            var shared = $"Data Source={Path.Combine(dir, "c.db")};Pooling=False";
            using (var conn = new SqliteConnection(shared))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE runwick_outbox_messages (id INTEGER PRIMARY KEY, body TEXT); INSERT INTO runwick_outbox_messages (body) VALUES ('m');";
                cmd.ExecuteNonQuery();
            }

            await RunwickSqliteMigrations.MigrateAsync(shared, Ct);
            using (var conn = new SqliteConnection(shared))
            {
                conn.Open();
                Assert.Equal("m", Scalar(conn, "SELECT body FROM runwick_outbox_messages"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Case", "SQL-10")]
    public async Task Concurrent_migrations_apply_once()
    {
        var dir = Directory.CreateTempSubdirectory("runwick-sqlite-mig-").FullName;
        try
        {
            var cs = $"Data Source={Path.Combine(dir, "a.db")}";
            var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            {
                try
                {
                    return (Result: await RunwickSqliteMigrations.MigrateAsync(cs, Ct), Code: (string?)null);
                }
                catch (SqliteMigrationException ex)
                {
                    return (Result: (SqliteMigrationResult?)null, Code: ex.Code);
                }
            }));
            Assert.All(runs, r => Assert.True(r.Result is not null || r.Code == "migration_lock_timeout", r.Code));
            Assert.Single(runs, r => r.Result is { AppliedPhases.Count: > 0 });
            Assert.Single(runs.Where(r => r.Result is not null).Select(r => r.Result!.StoreId).Distinct());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Case", "SQL-05")]
    public void Read_deadlines_interrupt_only_the_snapshot_that_registered_them()
    {
        using var conn = new SqliteConnection("Data Source=:memory:;Pooling=False");
        conn.Open();
        using var old = new CancellationTokenSource();
        using var current = new CancellationTokenSource();
        using var failed = new CancellationTokenSource();
        using var closed = new CancellationTokenSource();
        const string query = "WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<100) SELECT sum(tick(i)) FROM n";
        Assert.Equal("1", SqRunner.ReadSnapshot(conn, c => Scalar(c, "SELECT 1"), old.Token));
        // Fire the previous deadline from inside sqlite3_step on the same
        // connection. An interrupt that escaped the old read would abort it.
        conn.CreateFunction("tick", (int i) => { old.Cancel(); return i; });
        Assert.Equal("5050", SqRunner.ReadSnapshot(conn, c => Scalar(c, query), current.Token));
        conn.CreateFunction("tick", (int i) => { current.Cancel(); return i; });
        var error = Assert.Throws<SqliteException>(() => SqRunner.ReadSnapshot(conn, c => Scalar(c, query), current.Token));
        Assert.Equal(9, error.SqliteErrorCode);
        Assert.False(SqExecutor.InTransaction(conn));

        // BEGIN failure must neither commit the outer transaction nor
        // leave its interrupt armed when the reader thread drops the handle.
        SqFile.ExecCached(conn, "BEGIN");
        Assert.Throws<SqliteException>(() => SqRunner.ReadSnapshot(conn, _ => 0, failed.Token));
        Assert.True(SqExecutor.InTransaction(conn));
        SqFile.ExecCached(conn, "ROLLBACK");
        Assert.Throws<InvalidOperationException>(() => SqRunner.ReadSnapshot<int>(conn, _ => throw new InvalidOperationException(), closed.Token));
        conn.Close();
        failed.Cancel();
        closed.Cancel();
    }

    [Fact]
    [Trait("Case", "SQL-05")]
    public void Read_deadline_between_statements_still_stops_the_next_query()
    {
        using var conn = new SqliteConnection("Data Source=:memory:;Pooling=False");
        conn.Open();
        using var deadline = new CancellationTokenSource();
        var calls = 0;
        conn.CreateFunction("tick", (int i) => { calls++; return i; });
        var error = Assert.Throws<SqliteException>(() => SqRunner.ReadSnapshot(conn, c =>
        {
            Assert.Equal("1", Scalar(c, "SELECT 1"));
            deadline.Cancel(); // No statement is executing when sqlite3_interrupt runs.
            return Scalar(c, "WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<10000) SELECT sum(tick(i)) FROM n");
        }, deadline.Token));
        Assert.Equal(9, error.SqliteErrorCode);
        Assert.True(calls < 10000);
        Assert.False(SqExecutor.InTransaction(conn));
        Assert.Equal("50005000", Scalar(conn, "WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<10000) SELECT sum(i) FROM n"));
    }

    [Fact]
    [Trait("Case", "SQL-05")]
    public void Read_deadline_during_mapping_does_not_return_a_late_result()
    {
        using var conn = new SqliteConnection("Data Source=:memory:;Pooling=False");
        conn.Open();
        using var deadline = new CancellationTokenSource();
        var error = Assert.Throws<SqliteException>(() => SqRunner.ReadSnapshot(conn, c =>
        {
            var value = Scalar(c, "SELECT 1");
            deadline.Cancel();
            return value;
        }, deadline.Token));
        Assert.Equal(9, error.SqliteErrorCode);
        Assert.False(SqExecutor.InTransaction(conn));
    }

    // ------------------------------------------------------------------ SQL-02 another writer holds the lock

    [Fact]
    [Trait("Case", "SQL-02")]
    public async Task Exhausted_dispatch_lock_retries_leave_no_job_or_receipt_and_allow_same_operation_retry()
    {
        var (f, c) = await OpenAsync("sql02busy");
        await using var _ = f;
        var runner = c.Services.GetRequiredService<SqRunner>();
        var prepared = c.Prepared.Prepare(new PingJob("busy"));
        var before = runner.BusyConflicts;

        // Keep the lock until the public dispatch has returned, independent of scheduler delays.
        using (var holder = Raw(f))
        using (var transaction = holder.BeginTransaction(deferred: false))
        {
            var failure = await Assert.ThrowsAsync<StoreUnavailableException>(() => c.Prepared.DispatchAsync(prepared, Ct));
            var refusal = Assert.IsType<StoreNotAppliedException>(failure.InnerException);
            Assert.Equal("transient_conflict_exhausted", refusal.Code);
            Assert.Equal(5, Assert.IsType<SqliteException>(refusal.InnerException).SqliteErrorCode);
            Assert.Equal(4L, runner.BusyConflicts - before);
        }

        Assert.Empty((await f.ReadCommittedSnapshot()).Model.Jobs);
        Assert.Equal(DispatchResolutionStatus.NotObserved, (await c.Prepared.ResolveAsync(prepared.OperationId, Ct)).Status);
        var receipt = await c.Prepared.DispatchAsync(prepared, Ct);
        Assert.Equal(DispatchDisposition.Created, receipt.Disposition);
        Assert.Equal(prepared.OperationId, receipt.OperationId);
        Assert.Equal(receipt, await c.Prepared.DispatchAsync(prepared, Ct));
        Assert.Equal(receipt, (await c.Prepared.ResolveAsync(prepared.OperationId, Ct)).Receipt);
        Assert.Single((await f.ReadCommittedSnapshot()).Model.Jobs);
    }

    [Fact]
    [Trait("Case", "SQL-02")]
    public async Task A_held_write_lock_delays_the_command_which_applies_once_after_release_or_expires()
    {
        var (f, c) = await OpenAsync("sql02");
        await using var _ = f;
        c.Services.GetRequiredService<SqliteStoreRegistration>().Options.WriterBusyTimeout = TimeSpan.FromMilliseconds(150);
        var runner = c.Services.GetRequiredService<SqRunner>();

        // The lock holder is a separate OS process (driver-contract-suite §5): a Peer that runs BEGIN IMMEDIATE on the file.
        var holder = await f.StartPeer("holder");

        // Microsoft.Data.Sqlite retries a busy statement for its 1 s command timeout, so a hold shorter than that is
        // only a longer wait; 1.5 s makes the runner see SQLITE_BUSY and retry the whole transaction.
        var hold = holder.SendAsync("holdWriter", new JsonObject { ["ms"] = 1500 });
        await holder.WaitForEventAsync("writerHeld");
        var dispatch = c.Dispatcher.DispatchAsync(new PingJob("held"), cancellationToken: Ct);
        await Task.Delay(1000, Ct);
        Assert.False(dispatch.IsCompleted);
        await hold;
        var receipt = await dispatch;
        Assert.Equal(DispatchDisposition.Created, receipt.Disposition);
        Assert.True(runner.BusyConflicts > 0);
        Assert.Single((await f.ReadCommittedSnapshot()).Model.Jobs);

        hold = holder.SendAsync("holdWriter", new JsonObject { ["ms"] = 1500 });
        await holder.WaitForEventAsync("writerHeld");
        var expired = await c.ReserveAsync(notAfter: DateTimeOffset.UtcNow.AddMilliseconds(300));
        Assert.Equal(StoreStatus.CommandExpired, expired.Status);
        await hold;

        Assert.Equal("pending", Assert.Single((await f.ReadCommittedSnapshot()).Model.Jobs).State);
    }

    // ------------------------------------------------------------------ SQL-12 batches and set-based dispatch

    [Fact]
    [Trait("Case", "SQL-12")]
    public async Task Set_based_DispatchMany_crosses_the_parameter_chunk_boundary()
    {
        var (f, c) = await OpenAsync("sql12a");
        await using var _ = f;
        SqliteStore.ParameterLimit = 64;
        try
        {
            var items = Enumerable.Range(0, 100).Select(i => new BatchDispatchItem(new PingJob("p" + i))).ToList();
            var receipt = await c.Dispatcher.DispatchManyAsync(items, cancellationToken: Ct);
            Assert.Equal(100, receipt.Items.Count);
            Assert.All(receipt.Items, i => Assert.Equal(DispatchDisposition.Created, i.Receipt!.Disposition));
        }
        finally
        {
            SqliteStore.ParameterLimit = SqliteStore.MaxParameters;
        }

        var snapshot = await f.ReadCommittedSnapshot();
        Assert.Empty(SnapshotInvariants.Violations(snapshot.Model));
        Assert.Equal(100, snapshot["jobs"].Count);
        Assert.Equal(100, snapshot["job_payloads"].Count);
        Assert.Equal(100, snapshot["job_generations"].Count);
        Assert.Equal(100, snapshot["queue_events"].Count(e => e.Contains("event_kind=dispatched;", StringComparison.Ordinal)));

        // Every job reads back as one dispatched one by one would: reservable with its own payload.
        var claimed = await c.ReserveAndBeginAsync(32);
        Assert.Equal(32, claimed.Value!.Outcomes.Count(o => o.Status == StoreStatus.Applied));
    }

    [Fact]
    [Trait("Case", "SQL-12")]
    public async Task RenewMany_of_64_with_a_stale_member_commits_once()
    {
        var (f, c) = await OpenAsync("sql12b");
        await using var _ = f;
        await c.Dispatcher.DispatchManyAsync([.. Enumerable.Range(0, 64).Select(i => new BatchDispatchItem(new ResourceJob("j" + i, "r" + i)))],
            cancellationToken: Ct);
        var leases = new List<LeaseHandle>();
        for (var i = 0; i < 2; i++)
        {
            leases.AddRange((await c.ReserveAndBeginAsync(32)).Value!.Outcomes.Select(o => o.Reserved!.Lease.Handle));
        }

        Assert.Equal(64, leases.Count);
        leases[10] = leases[10] with { OwnershipToken = Guid.NewGuid() };
        var runner = c.Services.GetRequiredService<SqRunner>();
        var commits = runner.Commits;
        var reply = await c.RenewManyAsync(leases);
        Assert.Equal(63, reply.Value!.Outcomes.Count(o => o.Status == StoreStatus.Applied));
        Assert.Equal(StoreStatus.StaleLease, reply.Value.Outcomes[10].Status);
        Assert.Equal(commits + 1, runner.Commits);

        var finishCommits = runner.Commits;
        var finished = await c.FinishManyAsync([.. leases.Where((_, i) => i != 10).Take(32).Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded))]);
        Assert.All(finished.Value!.Outcomes, o => Assert.Equal(StoreStatus.Applied, o.Status));
        Assert.Equal(finishCommits + 1, runner.Commits);
        Assert.Empty(SnapshotInvariants.Violations((await f.ReadCommittedSnapshot()).Model));
    }
}
