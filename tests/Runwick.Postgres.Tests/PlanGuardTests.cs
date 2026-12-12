using System.Text.RegularExpressions;
using Npgsql;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Postgres.Store;
using Runwick.Protocol;
using static Runwick.Postgres.Tests.DispatchSupport;

namespace Runwick.Postgres.Tests;

/// <summary>
/// Migration 0031_plan_guard (04 Changes 2026-12-04): a driver-owned function call runs its transaction on cached generic
/// plans behind <c>runwick.rw_plan_guard()</c>, which discards a connection's plans whenever a guarded table crosses a size
/// class, so a plan built on a nearly empty table never outlives it. The two name domains check the same grammar cheaper.
/// </summary>
[Collection("PlanMeasurements")]
[Trait("Item", "PF2-PG-PLAN")]
public sealed class PlanGuardTests
{
    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Tables with two or more indexes that stay small whatever the job volume (or hold no rows: the partitioned parent).</summary>
    static readonly string[] SmallByDesign =
    [
        "storage_commands", "store_metadata", "schedules", "concurrency_scopes", "rate_scopes",
        "worker_instances", "worker_capabilities", "worker_subscriptions",
    ];

    /// <summary>Growing tables whose every index leads with run_id: each query reads one run, so no plan can go wrong (24 §5).</summary>
    static readonly string[] KeyedByRun = ["wf_inbox", "wf_steps", "wf_history"];

    /// <summary>
    /// Growing tables with one secondary index for an operator filter: wf_attributes (name, value, run_id). Writes and reads by the
    /// engine use the run_id primary key; only the operator filters (lookup, and list, stats and compare by attribute) read the second index, off the job path, so a
    /// misjudged plan there costs one slow operator page, never a stalled claim (24 §5).
    /// </summary>
    static readonly string[] FilterIndex = ["wf_attributes"];

    const string RowsReadSql = """
        SELECT ((SELECT coalesce(sum(idx_tup_read), 0) FROM pg_stat_user_indexes WHERE schemaname = 'runwick')
              + (SELECT coalesce(sum(seq_tup_read), 0) FROM pg_stat_user_tables WHERE schemaname = 'runwick'))::bigint
        """;


    static async Task DispatchAsync(TestClient c, int jobs, string prefix)
    {
        for (var i = 0; i < jobs; i += 100)
        {
            await c.Dispatcher.DispatchManyAsync(
                [.. Enumerable.Range(i, Math.Min(100, jobs - i)).Select(n => new BatchDispatchItem(new PingJob(prefix + n)))], cancellationToken: Ct);
        }
    }

    static async Task ClaimAndFinishAsync(TestClient c, int jobs)
    {
        for (var done = 0; done < jobs;)
        {
            var claimed = await c.ReserveAndBeginAsync(Math.Min(32, jobs - done));
            Assert.Equal(StoreStatus.Applied, claimed.Status);
            var leases = claimed.Value!.Outcomes.Select(o => o.Begun!.Lease.Handle).ToList();
            Assert.NotEmpty(leases);
            var finished = await c.FinishManyAsync([.. leases.Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded))]);
            Assert.Equal(StoreStatus.Applied, finished.Status);
            done += leases.Count;
        }
    }

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "PLAN-01")]
    public async Task Rows_read_per_job_stay_linear_as_the_tables_grow_on_the_same_connections()
    {
        // One store for the whole case: a wrong cached plan lives on the pooled connections that built it.
        await using var f = await DriverFixture.StartAsync(Ns("plan01"));
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        long before;
        try
        {
            await DispatchAsync(c, 4000, "a");
            await ClaimAndFinishAsync(c, 2000);
            before = await SettledAsync(f, RowsReadSql, idle: true);

            await DispatchAsync(c, 2000, "b");
            await ClaimAndFinishAsync(c, 2000);
        }
        finally
        {
            // The store's backends exit and report their last counters.
            await c.DisposeAsync();
        }

        var after = await SettledAsync(f, RowsReadSql);
        var perJob = (after - before) / 2000.0;
        TestContext.Current.TestOutputHelper?.WriteLine($"PLAN-01 rows read per job (dispatch + claim + finish): {perJob:F1}");

        // Measured about 32 rows per job. Before the guard analyzed small tables it was about 3,700 (the profile trigger's
        // job lookup on the name-list index), and 25,000-27,000 with DISCARD PLANS removed as well; bound at 3x.
        Assert.True(perJob < MaxRowsPerJob, $"rows read per job {perJob:F1} >= {MaxRowsPerJob}: a cached plan reads far more than it should");
    }

    const double MaxRowsPerJob = 100;

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "PLAN-02")]
    public async Task A_size_class_change_discards_the_connections_plans_and_only_its_own()
    {
        await using var f = await DriverFixture.StartAsync(Ns("plan02"));
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));

        // scaling_events grows here by plain inserts (no store call runs the guard meanwhile), straight into the 1 MB class,
        // where the guard only discards: no ANALYZE, by the guard or autovacuum, may invalidate the plans behind the test's back.
        await f.ExecAsync("ALTER TABLE runwick.scaling_events SET (autovacuum_enabled = false)");
        var sources = (PgDataSources)c.Services.GetService(typeof(PgDataSources))!;
        await using var guarded = await sources.For(PgLane.Producer).OpenConnectionAsync(Ct);
        await using var other = new NpgsqlConnection(f.AdminConnectionString);
        await other.OpenAsync(Ct);
        const string Prepare = "PREPARE rw_probe(text) AS SELECT event_id FROM runwick.scaling_events WHERE application = $1";
        await ExecAsync(guarded, Prepare);
        await ExecAsync(other, Prepare);

        async Task<(long Rows, string? Sig)> GuardedEstimateAsync()
        {
            await ExecAsync(guarded, ResetThrottle);
            await using var tx = await guarded.BeginTransactionAsync(Ct);
            await ScalarAsync(guarded, "SELECT runwick.rw_plan_guard()", tx);
            var rows = Estimate((await ScalarAsync(guarded, "EXPLAIN EXECUTE rw_probe('x')", tx))!);
            await tx.CommitAsync(Ct);
            return (rows, await ScalarAsync(guarded, "SELECT current_setting('runwick.plan_sig', true)"));
        }

        async Task<long> OtherEstimateAsync()
        {
            await using var tx = await other.BeginTransactionAsync(Ct);
            await ScalarAsync(other, "SELECT set_config('plan_cache_mode', 'force_generic_plan', true)", tx);
            var rows = Estimate((await ScalarAsync(other, "EXPLAIN EXECUTE rw_probe('x')", tx))!);
            await tx.CommitAsync(Ct);
            return rows;
        }

        const string Tuples = "SELECT reltuples::bigint FROM pg_class WHERE oid = 'runwick.scaling_events'::regclass";
        var tuples = await f.CountAsync(Tuples);
        var (rows1, sig1) = await GuardedEstimateAsync();
        var otherRows1 = await OtherEstimateAsync();
        Assert.Equal(new string('0', 17), sig1); // 17 guarded tables, scaling_events the 13th

        for (var i = 0; await f.CountAsync("SELECT pg_relation_size('runwick.scaling_events'::regclass)") < 1048576; i++)
        {
            Assert.True(i < 50, "scaling_events did not reach 1 MB");
            await f.ExecAsync("""
                INSERT INTO runwick.scaling_events (application, event_id, instance_id, pool_name, old_target, new_target, reason, created_at)
                SELECT 'plan02', gen_random_uuid(), gen_random_uuid(), 'pool', 0, 1, repeat('r', 64), now() FROM generate_series(1, 1000)
                """);
        }

        // The guarded connection sees the new class, drops its plans and plans again with the real size; the other
        // connection, which never ran the guard, keeps the plan it built on the empty table.
        var (rows2, sig2) = await GuardedEstimateAsync();
        Assert.Equal(new string('0', 12) + "30000", sig2);
        Assert.True(rows2 > rows1, $"guarded estimate {rows1} -> {rows2}: the cached plan was not rebuilt");
        Assert.Equal(otherRows1, await OtherEstimateAsync());
        Assert.Equal(tuples, await f.CountAsync(Tuples));

        // Same signature: nothing is discarded.
        Assert.Equal((rows2, sig2), await GuardedEstimateAsync());
        await ExecAsync(guarded, "DEALLOCATE rw_probe");
    }

    /// <summary>The guard reads the sizes at most every 50 ms per connection; a test makes the next call read them.</summary>
    const string ResetThrottle = "SELECT set_config('runwick.plan_next', '0', false)";

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "PLAN-06")]
    public async Task The_first_growth_of_jobs_is_analyzed_and_job_lookups_then_use_the_primary_key()
    {
        await using var f = await DriverFixture.StartAsync(Ns("plan06"));
        await f.ExecAsync("ALTER TABLE runwick.jobs SET (autovacuum_enabled = false)");
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        const string Analyzed = "SELECT (reltuples > 0)::int FROM pg_class WHERE oid = 'runwick.jobs'::regclass";
        Assert.Equal(0, await f.CountAsync(Analyzed));

        // Add jobs through the store until jobs passes 64 kB; the next size check of a store connection analyzes it.
        var batches = 0;
        for (; await f.CountAsync(Analyzed) == 0; batches++)
        {
            Assert.True(batches < 60, "jobs was never analyzed");
            if (await f.CountAsync("SELECT pg_relation_size('runwick.jobs'::regclass)") >= 65536)
            {
                await Task.Delay(60, Ct);
            }

            await DispatchAsync(c, 50, "w" + batches + "-");
        }

        var jobs = await Jobs(f);
        TestContext.Current.TestOutputHelper?.WriteLine($"PLAN-06 jobs analyzed after {jobs} jobs");
        Assert.InRange(jobs, 50, 2000);

        // From here the trigger's join and the foreign-key checks find a job by its primary key: the name-list index,
        // which starts with application alone, is not read for them.
        const string NameList = "SELECT idx_tup_read FROM pg_stat_user_indexes WHERE schemaname = 'runwick' AND indexrelname = 'jobs_name_list'";
        var before = await SettledAsync(f, NameList, idle: true);
        await DispatchAsync(c, 1000, "after-");
        await c.DisposeAsync();
        var read = await SettledAsync(f, NameList) - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"PLAN-06 jobs_name_list rows read over 1,000 jobs: {read}");
        Assert.Equal(0, read);
    }

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "PLAN-07")]
    public async Task A_role_that_may_not_analyze_gets_a_warning_and_the_call_still_succeeds()
    {
        await using var f = await DriverFixture.StartAsync(Ns("plan07"));
        await f.ExecAsync("ALTER TABLE runwick.scaling_events SET (autovacuum_enabled = false)");
        await f.ExecAsync("""
            INSERT INTO runwick.scaling_events (application, event_id, instance_id, pool_name, old_target, new_target, reason, created_at)
            SELECT 'plan07', gen_random_uuid(), gen_random_uuid(), 'pool', 0, 1, repeat('r', 64), now() FROM generate_series(1, 700)
            """);
        Assert.InRange(await f.CountAsync("SELECT pg_relation_size('runwick.scaling_events'::regclass)"), 65536, 262143);
        const string Tuples = "SELECT reltuples::bigint FROM pg_class WHERE oid = 'runwick.scaling_events'::regclass";
        var tuples = await f.CountAsync(Tuples);
        Assert.True(tuples <= 0, "scaling_events already has statistics of its rows");
        var role = "rw_plan07_" + Guid.NewGuid().ToString("N")[..8];
        await f.ExecAsync($"CREATE ROLE {role}; GRANT USAGE ON SCHEMA runwick TO {role}");
        try
        {
            var warnings = new List<string>();
            await using (var conn = new NpgsqlConnection(f.AdminConnectionString))
            {
                await conn.OpenAsync(Ct);
                conn.Notice += (_, e) => warnings.Add(e.Notice.MessageText);
                await ExecAsync(conn, $"SET ROLE {role}");
                await using (var tx = await conn.BeginTransactionAsync(Ct))
                {
                    await ScalarAsync(conn, "SELECT runwick.rw_plan_guard()", tx);
                    await tx.CommitAsync(Ct);
                }

                Assert.Equal(new string('0', 12) + "10000", await ScalarAsync(conn, "SELECT current_setting('runwick.plan_sig', true)"));
                Assert.Single(warnings);
                Assert.Equal(tuples, await f.CountAsync(Tuples));

                // The same connection, past the throttle: no new crossing, no new warning.
                await ExecAsync(conn, ResetThrottle);
                await ScalarAsync(conn, "SELECT runwick.rw_plan_guard()");
                Assert.Single(warnings);
                await ExecAsync(conn, "RESET ROLE");

                // A role that may analyze, at its first crossing, does.
                await ExecAsync(conn, "SELECT set_config('runwick.plan_sig', '', false), set_config('runwick.plan_next', '0', false)");
                await ScalarAsync(conn, "SELECT runwick.rw_plan_guard()");
                Assert.Equal(700, await f.CountAsync(Tuples));
            }
        }
        finally
        {
            await f.ExecAsync($"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }


    /// <summary>
    /// A statistics counter once it has settled: backends report about once a second while busy and only after 10 s once
    /// idle (<paramref name="idle"/>: wait that out first, the store's connections stay open), or when they exit. Two
    /// reads 1.5 s apart must agree (at most 20 s).
    /// </summary>
    static async Task<long> SettledAsync(DriverFixture f, string sql, bool idle = false)
    {
        if (idle)
        {
            await Task.Delay(TimeSpan.FromSeconds(11), Ct);
        }

        var last = await f.CountAsync(sql);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1500, Ct);
            var now = await f.CountAsync(sql);
            if (now == last)
            {
                return now;
            }

            last = now;
        }

        return last;
    }

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "PLAN-03")]
    public async Task Only_driver_owned_function_calls_run_the_guard_and_its_settings_end_with_the_transaction()
    {
        await using var f = await DriverFixture.StartAsync(Ns("plan03"));
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));

        // The guard's settings hold for its transaction only.
        var sources = new PgDataSources(f.ClientConnectionString("plan03"), "runwick:" + f.Application, new ProducerOptions().MaxConcurrentCalls);
        await using (sources)
        {
            await using (var conn = await sources.For(PgLane.Producer).OpenConnectionAsync(Ct))
            {
                const string Settings = """
                    SELECT current_setting('plan_cache_mode') || ',' || current_setting('enable_seqscan') || ','
                        || current_setting('enable_hashjoin') || ',' || current_setting('enable_mergejoin')
                    """;
                await using (var tx = await conn.BeginTransactionAsync(Ct))
                {
                    await ScalarAsync(conn, "SELECT runwick.rw_plan_guard()", tx);
                    Assert.Equal("force_generic_plan,off,off,off", await ScalarAsync(conn, Settings, tx));
                    await tx.CommitAsync(Ct);
                }

                Assert.Equal("force_custom_plan,on,on,on", await ScalarAsync(conn, Settings));
                await ExecAsync(conn, "SELECT set_config('runwick.plan_sig', '', false), set_config('runwick.plan_next', '0', false)");
            }

            // Statement-path operations (Describe, SetQueueState) never run it; a function call (Dispatch) does.
            var runner = new PgRunner(sources, f.Faults, TimeProvider.System);
            var store = new PgStore(sources, runner, TimeProvider.System);
            await store.DescribeAsync(f.Application, Ct);
            Assert.Equal(StoreStatus.Applied, (await store.SetQueueStateAsync(f.Application, "default", false, null, Guid.CreateVersion7(),
                DateTimeOffset.UtcNow.AddSeconds(30), Ct)).Status);
            Assert.True(string.IsNullOrEmpty(await SignatureAsync(sources)), "a statement-path call ran the guard");

            var p = c.Prepared.Prepare(new PingJob("call"));
            Assert.Equal(StoreStatus.Applied, (await store.DispatchAsync(Command(p, application: c.Application), Ct)).Status);
            Assert.Equal(17, (await SignatureAsync(sources))?.Length);
        }

        // A staged call runs on the caller's transaction and never runs it.
        await using var business = await OpenBusinessAsync(f);
        await using (var tx = await business.BeginTransactionAsync(Ct))
        {
            await Staging(c).StageAsync(new PingJob("staged"), tx, cancellationToken: Ct);
            Assert.NotEqual("force_generic_plan", await ScalarAsync(business, "SELECT current_setting('plan_cache_mode')", tx));
            await tx.CommitAsync(Ct);
        }

        Assert.True(string.IsNullOrEmpty(await ScalarAsync(business, "SELECT current_setting('runwick.plan_sig', true)")), "a staged call ran the guard");
    }

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "PLAN-04")]
    public async Task Every_growing_table_with_two_indexes_is_guarded_or_small_by_design()
    {
        await using var f = await DriverFixture.StartAsync(Ns("plan04"));
        var tables = await TextAsync(f, """
            SELECT c.relname FROM pg_class AS c JOIN pg_namespace AS n ON n.oid = c.relnamespace
            WHERE n.nspname = 'runwick' AND c.relkind IN ('r', 'p')
              AND (SELECT count(*) FROM pg_index AS i WHERE i.indrelid = c.oid) >= 2
            """);
        var source = (await TextAsync(f, "SELECT prosrc FROM pg_proc WHERE proname = 'rw_plan_guard' AND pronamespace = 'runwick'::regnamespace")).Single();
        var list = Regex.Match(source, @"c_tables CONSTANT text\[\] := ARRAY\[(.*?)\]", RegexOptions.Singleline);
        Assert.True(list.Success, "the guard's table list was not found");
        var guarded = Regex.Matches(list.Groups[1].Value, @"'([a-z_]+)'").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        var forgotten = tables.Where(t => !guarded.Contains(t) && !SmallByDesign.Contains(t) && !KeyedByRun.Contains(t) && !FilterIndex.Contains(t)).ToList();
        Assert.True(forgotten.Count == 0, "neither guarded nor small by design: " + string.Join(", ", forgotten));
        var unknown = guarded.Where(t => !tables.Contains(t)).ToList();
        Assert.True(unknown.Count == 0, "guarded but not a table with two indexes: " + string.Join(", ", unknown));
        var both = SmallByDesign.Where(guarded.Contains).ToList();
        Assert.True(both.Count == 0, "both guarded and small by design: " + string.Join(", ", both));
        Assert.Equal(17, guarded.Count);
    }

    [Theory]
    [Trait("Category", "Contract")]
    [Trait("Case", "PLAN-05")]
    [InlineData("rw_identifier", 128)]
    [InlineData("rw_job_name", 200)]
    public async Task Name_domains_accept_and_refuse_the_same_values_as_before(string domain, int max)
    {
        await using var f = await DriverFixture.StartAsync(Ns("plan05"));
        await using var conn = new NpgsqlConnection(f.AdminConnectionString);
        await conn.OpenAsync(Ct);

        async Task<string?> CastAsync(string value)
        {
            using var cmd = new NpgsqlCommand($"SELECT @v::runwick.{domain}", conn);
            cmd.Parameters.AddWithValue("v", value);
            try
            {
                await cmd.ExecuteScalarAsync(Ct);
                return null;
            }
            catch (PostgresException ex)
            {
                return ex.SqlState;
            }
        }

        foreach (var ok in new[] { "a", "Z", "9", new string('a', max), "a.b", "a_b", "a-b", "A9.z_0-x" })
        {
            Assert.Null(await CastAsync(ok));
        }

        foreach (var bad in new[] { "", new string('a', max + 1), ".a", "_a", "-a", "a b", "é", "aé", "a\n", "\na", "a\tb" })
        {
            Assert.Equal("23514", await CastAsync(bad));
        }
    }

    static long Estimate(string planFirstLine) => long.Parse(Regex.Match(planFirstLine, @"rows=(\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

    static async Task<string?> SignatureAsync(PgDataSources sources)
    {
        await using var conn = await sources.For(PgLane.Producer).OpenConnectionAsync(Ct);
        return await ScalarAsync(conn, "SELECT current_setting('runwick.plan_sig', true)");
    }

    static async Task<string?> ScalarAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null)
    {
        using var cmd = new NpgsqlCommand(sql, conn, tx);
        var value = await cmd.ExecuteScalarAsync(Ct);
        return value is null or DBNull ? null : value.ToString();
    }

    static async Task ExecAsync(NpgsqlConnection conn, string sql)
    {
        using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(Ct);
    }
}
