using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Runwick.Harness.Store;
using Runwick.Postgres.Migrations;

namespace Runwick.Postgres.Tests;

[Trait("Category", "Fault")]
[Trait("Item", "SP-005")]
[Trait("Case", "INIT-01")]
public sealed class MigrationTests
{
    const string SpecManifest = """
        {"manifestVersion":1,"schemaRevision":36,"protocolEpochs":[1],"receiptCodecs":[1],"commandFingerprintVersions":[1],
         "windowFingerprintVersions":[1],"retryEvaluators":["exponential-v1"],
         "operations":{"Describe":[1],"RegisterApplication":[1],"RegisterQueue":[1],"RegisterScope":[1],"Dispatch":[1],
           "DispatchMany":[1],"ResolveCommand":[1],"ReadinessProbe":[1,2],"PublishPresence":[1],"ListExpiredLeases":[1],
           "Reserve":[1],"Begin":[1],"Renew":[1],"Finish":[1],"Recover":[1],"ReleaseReservation":[1],"SetQueueState":[1],
           "Cancel":[1],"ManualRetry":[1],"RerunSucceeded":[1],"EditScopePolicy":[1],"EventsSince":[1],
           "ActivateCapabilities":[1],"EditRatePolicy":[1],"ListUnsupportedBacklog":[1],"ReceiveOutbox":[1],
           "RegisterSchedule":[1],"MaterializeOccurrences":[1],"SetScheduleState":[1],"UpdateSchedule":[1],"TriggerSchedule":[1],
           "ResolveCatchUp":[1],"RecordScheduleEvaluationFailure":[1],"RevalidateSchedule":[1],
           "SetPoolOverride":[1],"EstimateDemand":[1],"RecordScalingEvent":[1],"RenewMany":[1],"ReserveAndBegin":[1],
           "FinishMany":[1],"RecordDisclosure":[1],"CleanupBatch":[1],"EditRetentionPolicy":[1],
           "ManagementDispatch":[1]},
         "expandCompatibleBinaries":[]}
        """;

    static string Ns(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>Every phase of every migration, in apply order.</summary>
    static readonly string[] AllPhases = [.. PgMigrator.Migrations.SelectMany(m => new[] { "expand", "validate", "activate" }.Select(p => m.Id + ":" + p))];

    static async Task<(long Revision, int Epoch, string Mode, string Manifest, byte[] Digest)> ReadMetadataAsync(string cs)
    {
        var conn = new NpgsqlConnection(cs);
        await using (conn)
        {
            await conn.OpenAsync();
            using var cmd = new NpgsqlCommand(
                "SELECT schema_revision, protocol_epoch, migration_mode, compatibility_manifest::text, manifest_digest FROM runwick.store_metadata", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            return (r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), (byte[])r[4]);
        }
    }

    [Fact]
    public async Task Fresh_run_installs_revision_epoch_and_manifest_and_rerun_is_a_no_op()
    {
        var server = await StoreServer.SharedAsync();
        var db = await server.CreateEmptyDatabaseAsync(Ns("init_fresh"));
        try
        {
            var cs = server.ConnectionStringFor(db, pooling: false);
            var first = await RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken);
            Assert.Equal(AllPhases, first.AppliedPhases);
            Assert.Equal(PgMigrator.CurrentRevision, first.SchemaRevision);

            var meta = await ReadMetadataAsync(cs);
            Assert.Equal((PgMigrator.CurrentRevision, 1, "normal"), (meta.Revision, meta.Epoch, meta.Mode));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(SpecManifest), JsonNode.Parse(meta.Manifest)));
            Assert.Equal(PgMigrator.Manifest().Digest, meta.Digest);

            await using (var conn = new NpgsqlConnection(cs))
            {
                await conn.OpenAsync();
                using var cmd = new NpgsqlCommand("""
                    SELECT 'fillfactor=70' = ANY(t.reloptions)
                       AND i.indisvalid AND i.indnatts = 3
                       AND pg_get_indexdef(i.indexrelid, 1, true) = 'application'
                       AND pg_get_indexdef(i.indexrelid, 2, true) = 'queue'
                       AND pg_get_indexdef(i.indexrelid, 3, true) = 'state'
                       AND i.indpred IS NOT NULL
                    FROM pg_index i JOIN pg_class t ON t.oid = i.indrelid
                    WHERE i.indexrelid = 'runwick.wf_runs_active_ix'::regclass
                      AND t.oid = 'runwick.wf_runs'::regclass
                    """, conn);
                Assert.True((bool?)await cmd.ExecuteScalarAsync());
            }

            var second = await RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken);
            Assert.Empty(second.AppliedPhases);
            Assert.Equal(first.StoreId, second.StoreId);
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }

    [Theory]
    [InlineData("0001_layout2:expand", 0L)]
    [InlineData("0001_layout2:validate", 33L)]
    [InlineData("0001_layout2:activate", 33L)]
    [InlineData("0002_workflows:expand", 33L)]
    [InlineData("0002_workflows:validate", 34L)]
    [InlineData("0002_workflows:activate", 34L)]
    [InlineData("0003_workflow_checkpoints:expand", 34L)]
    [InlineData("0003_workflow_checkpoints:validate", 35L)]
    [InlineData("0003_workflow_checkpoints:activate", 35L)]
    [InlineData("0004_workflow_activity:expand", 35L)]
    [InlineData("0004_workflow_activity:validate", 36L)]
    public async Task Session_killed_after_a_phase_resumes_from_catalog_state(string killAfter, long revisionAfterKill)
    {
        var server = await StoreServer.SharedAsync();
        var ns = Ns("init_kill");
        var db = await server.CreateEmptyDatabaseAsync(ns);
        try
        {
            var cs = server.ConnectionStringFor(db, pooling: false);
            var admin = server.ConnectionStringFor(db, "rw:harness:admin", pooling: false);
            var migrator = new PgMigrator(cs, async (phase, conn) =>
            {
                if (phase == killAfter)
                {
                    await StoreServer.ExecAsync(admin, $"SELECT pg_terminate_backend({conn.ProcessID})");
                }
            });
            await Assert.ThrowsAnyAsync<Exception>(() => migrator.RunAsync(TestContext.Current.CancellationToken));

            var meta = await ReadMetadataAsync(admin);
            if (revisionAfterKill == 0)
            {
                // Never marks readiness falsely: still maintenance at revision 0, and a client rejects the store.
                Assert.Equal((0L, "maintenance"), (meta.Revision, meta.Mode));
                await using var f = new TemplateFreeClient(server, db, ns);
                await Assert.ThrowsAsync<StoreIncompatibleException>(f.EnsureReadyAsync);
            }
            else
            {
                Assert.Equal((revisionAfterKill, "normal"), (meta.Revision, meta.Mode));
            }

            var resumed = await RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken);
            var expectedRemaining = AllPhases.SkipWhile(p => p != killAfter).Skip(1);
            Assert.Equal(expectedRemaining, resumed.AppliedPhases);
            meta = await ReadMetadataAsync(admin);
            Assert.Equal((PgMigrator.CurrentRevision, 1, "normal"), (meta.Revision, meta.Epoch, meta.Mode));
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }

    [Fact]
    public async Task Concurrent_runners_are_serialized_by_the_advisory_lock()
    {
        var server = await StoreServer.SharedAsync();
        var db = await server.CreateEmptyDatabaseAsync(Ns("init_conc"));
        try
        {
            var cs = server.ConnectionStringFor(db, pooling: false);
            var results = await Task.WhenAll(
                RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken),
                RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken));
            Assert.Equal(AllPhases.Length, results.Sum(r => r.AppliedPhases.Count));
            Assert.Contains(results, r => r.AppliedPhases.Count == 0);
            Assert.Equal(results[0].StoreId, results[1].StoreId);

            var conn = new NpgsqlConnection(cs);
            await using (conn)
            {
                await conn.OpenAsync();
                using var cmd = new NpgsqlCommand("SELECT count(*) FROM runwick.schema_migrations WHERE state = 'applied'", conn);
                Assert.Equal(4L * PgMigrator.Migrations.Count, (long)(await cmd.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }

    [Fact]
    public async Task Checksum_mismatch_is_a_hard_error()
    {
        var server = await StoreServer.SharedAsync();
        var db = await server.CreateEmptyDatabaseAsync(Ns("init_sum"));
        try
        {
            var cs = server.ConnectionStringFor(db, pooling: false);
            await RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken);
            await StoreServer.ExecAsync(cs, "UPDATE runwick.schema_migrations SET checksum = sha256('tampered') WHERE phase = 'expand' AND migration_id = '0001_layout2'");
            var ex = await Assert.ThrowsAsync<PostgresMigrationException>(() => RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken));
            Assert.Equal("migration_checksum_mismatch", ex.Code);
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }

    [Fact]
    [Trait("Case", "INIT-02")]
    public async Task A_layout_1_store_is_refused_by_migrate_and_at_start_up()
    {
        var server = await StoreServer.SharedAsync();
        var ns = Ns("init_layout1");
        var db = await server.CreateEmptyDatabaseAsync(ns);
        try
        {
            var cs = server.ConnectionStringFor(db, pooling: false);
            await RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken);

            // What a layout-1 store looks like to this binary: its own ledger rows and a revision of 32 or below.
            await StoreServer.ExecAsync(cs, """
                DELETE FROM runwick.schema_migrations WHERE migration_id <> '0001_layout2';
                UPDATE runwick.schema_migrations SET migration_id = '0032_finish_and_claim', target_schema_revision = 32;
                UPDATE runwick.store_metadata SET schema_revision = 32;
                """);
            var ex = await Assert.ThrowsAsync<PostgresMigrationException>(() => RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken));
            Assert.Equal("schema_validation_failed", ex.Code);
            Assert.Contains("create a new database, or rename the old runwick schema", ex.Message, StringComparison.Ordinal);

            await using var client = new TemplateFreeClient(server, db, ns);
            var refused = await Assert.ThrowsAsync<StoreIncompatibleException>(client.EnsureReadyAsync);
            Assert.Contains("layout 1", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }

    [Fact]
    [Trait("Case", "WF-B2")]
    public async Task A_revision_33_store_upgrades_in_place_and_keeps_its_jobs()
    {
        var server = await StoreServer.SharedAsync();
        var ns = Ns("init_rev33");
        var db = await server.CreateEmptyDatabaseAsync(ns);
        try
        {
            var cs = server.ConnectionStringFor(db, pooling: false);
            var baseline = await new PgMigrator(cs) { Through = 1 }.RunAsync(TestContext.Current.CancellationToken);
            Assert.Equal(33, baseline.SchemaRevision);

            // A job written at revision 33 (by the 0.3.0 dispatch path, which 0002 does not touch). This binary's client
            // refuses an older store, so the revision is lifted only for the dispatch.
            // 0002 also replaces rw_plan_guard, which then sizes wf_runs and wf_waits: for the dispatch the lifted store gets that body
            // and two empty stand-ins of those tables; afterwards it is put back exactly as revision 33 had it.
            static string Guard(int migration, string from) => System.Text.RegularExpressions.Regex.Match(PgMigrator.Migrations[migration].SqlFor(false),
                from + @"FUNCTION runwick\.rw_plan_guard\(\).*?\$fn\$;", System.Text.RegularExpressions.RegexOptions.Singleline).Value;
            await StoreServer.ExecAsync(cs, "UPDATE runwick.store_metadata SET schema_revision = 36");
            await StoreServer.ExecAsync(cs, Guard(1, @"DROP ") + "CREATE TABLE runwick.wf_runs (); CREATE TABLE runwick.wf_waits ();");
            // Install the current renewal signatures for the same compatibility check, then restore both original bodies.
            await StoreServer.ExecAsync(cs, PgMigrator.Migrations[3].SqlFor(false));
            Guid job;
            await using (var client = new TemplateFreeClient(server, db, ns))
            {
                job = (await client.DispatchAsync()).JobId.Value;
            }

            static string OriginalRenew(string name) => System.Text.RegularExpressions.Regex.Match(PgMigrator.Migrations[0].SqlFor(false),
                @"CREATE FUNCTION runwick\." + name + @"\(.*?\$fn\$;", System.Text.RegularExpressions.RegexOptions.Singleline).Value;
            await StoreServer.ExecAsync(cs, """
                DROP FUNCTION runwick.renew_v1;
                DROP FUNCTION runwick.renew_many_v1;
                ALTER TABLE runwick.jobs DROP COLUMN workflow_steps, DROP COLUMN workflow_step_attempt;
                """ + OriginalRenew("renew_v1") + OriginalRenew("renew_many_v1"));
            await StoreServer.ExecAsync(cs, "UPDATE runwick.store_metadata SET schema_revision = 33");
            await StoreServer.ExecAsync(cs, "DROP TABLE runwick.wf_runs, runwick.wf_waits; DROP FUNCTION runwick.rw_plan_guard(); " + Guard(0, "CREATE "));
            await using (var stale = new TemplateFreeClient(server, db, ns))
            {
                var refused = await Assert.ThrowsAsync<StoreIncompatibleException>(stale.EnsureReadyAsync);
                Assert.Contains("run migrate to upgrade it in place", refused.Message, StringComparison.Ordinal);
            }

            var upgrade = await RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken);
            Assert.Equal(AllPhases.Skip(3), upgrade.AppliedPhases);
            Assert.Equal(36, upgrade.SchemaRevision);
            Assert.Equal(baseline.StoreId, upgrade.StoreId);

            var conn = new NpgsqlConnection(cs);
            await using (conn)
            {
                await conn.OpenAsync();
                using var cmd = new NpgsqlCommand("SELECT state FROM runwick.jobs WHERE job_id = @j", conn);
                cmd.Parameters.AddWithValue("j", job);
                Assert.Equal("pending", (string?)await cmd.ExecuteScalarAsync());
            }

            await using var after = new TemplateFreeClient(server, db, ns);
            await after.EnsureReadyAsync();
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }

    /// <summary>A producer-only client against a database that is not a template clone.</summary>
    sealed class TemplateFreeClient(StoreServer server, string database, string application) : IAsyncDisposable
    {
        readonly Microsoft.Extensions.DependencyInjection.ServiceProvider _provider = Build(server, database, application);

        static Microsoft.Extensions.DependencyInjection.ServiceProvider Build(StoreServer server, string database, string application)
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddLogging();
            services.AddRunwick(r => Runwick.Harness.Jobs.TestJobs.Register(r.Application(application).UsePostgres(server.ConnectionStringFor(database, "rw:local:work"))));
            return services.BuildServiceProvider();
        }

        public Task<DispatchReceipt> DispatchAsync() =>
            _provider.GetRequiredService<IJobDispatcher>().DispatchAsync(new Runwick.Harness.Jobs.PingJob("p"));

        public Task EnsureReadyAsync() =>
            _provider.GetRequiredService<Runwick.Hosting.RunwickRuntime>().EnsureReadyAsync(CancellationToken.None);

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }
}
