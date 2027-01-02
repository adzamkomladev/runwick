using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Sqlite.Tests;

/// <summary>
/// WF44 at scale on SQLite: with a million runs stored, list, stats and compare filtered by one and by two attributes answer inside
/// the management read budget (1 s, never <c>query_budget_exceeded</c>), exactly, through <c>runwick_wf_attributes_value</c>.
/// </summary>
[Trait("Category", "Load")]
[Trait("Item", "WF-B8")]
public sealed class SqliteWorkflowAttributeFilterScaleTests
{
    const int Bulk = 1_000_000, Tenants = 1_000;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", null, "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static List<string> Column(SqliteConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 600;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue("@" + name, value);
        }

        var rows = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(r.GetValue(r.FieldCount - 1)?.ToString() ?? "");
        }

        return rows;
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task Statistics_count_one_hundred_thousand_parked_runs_without_reading_their_inputs()
    {
        await using var f = await DriverFixture.StartAsync("sqwfstats_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        await using var w = WorkflowSuite.Host(f, new SuiteScripts());
        var session = w.Services.GetRequiredService<IManagementSession>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False"))
        {
            conn.Open();
            Column(conn, """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 100000)
                INSERT INTO runwick_wf_runs (run_id, application, name, version, queue, business_id, state, revision,
                    activation_seq, input, created_at, updated_at, chain_depth, generation)
                SELECT unhex(printf('%032x',i)), @app, 'test.suite', 1, 'default', 'w-' || i, 'waiting', 2,
                    2, zeroblob(1024), @now, @now, 0, 1 FROM n;
                INSERT INTO runwick_wf_waits (run_id, wait_id, kind, event_name, due_at, state, created_at)
                SELECT run_id, 'approval', 'event', 'approval', @now + 3600000, 'open', @now FROM runwick_wf_runs;
                """, ("app", f.Application), ("now", now));
            var plan = Column(conn, """
                EXPLAIN QUERY PLAN SELECT name, version, queue, coalesce(prior_state,state), error_code, count(*), min(created_at)
                FROM runwick_wf_runs WHERE application = @app GROUP BY 1,2,3,4,5
                """, ("app", f.Application));
            Assert.Contains(plan, line => line.Contains("COVERING INDEX runwick_wf_runs_stats", StringComparison.Ordinal));
        }

        var stats = await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(), Ct);
        Assert.Equal(100_000, stats.Total);
        Assert.Equal("waiting", Assert.Single(stats.Cells).State);
        Assert.Equal(0L, stats.Overdue);
        using (var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False"))
        {
            conn.Open();
            Column(conn, """
                UPDATE runwick_wf_waits SET due_at = @past
                WHERE run_id IN (SELECT run_id FROM runwick_wf_runs ORDER BY run_id LIMIT 1000)
                """, ("past", now - 3600000));
        }

        Assert.Equal(1000L, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(), Ct)).Overdue);

        // WF22 D reconciles a sparse completed page among parked runs. Keep the timestamps tied
        // to exercise the UUID cursor even when the remaining matches are sparse.
        using (var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False"))
        {
            conn.Open();
            Column(conn, """
                INSERT INTO runwick_wf_runs (run_id, application, name, version, queue, business_id, state, revision,
                    activation_seq, input, created_at, updated_at, chain_depth, generation, completed_at)
                SELECT unhex(printf('%032x',i)), @app, 'test.suite', 1, 'default', 'c-' || i,
                    'completed', 2, 2, zeroblob(1024), @now, @now, 0, 1, @now
                FROM (SELECT 100003 AS i UNION ALL SELECT 100001 UNION ALL SELECT 100002);
                """, ("app", f.Application), ("now", now));
        }

        var query = new WorkflowListQuery(State: "completed", Limit: 2);
        var page = await session.ListWorkflowsAsync(Admin, query, Ct);
        Assert.Equal(2, page.Items.Count);
        Assert.NotNull(page.Next);
        var last = await session.ListWorkflowsAsync(Admin, query with { Cursor = page.Next }, Ct);
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-0000000186a1"), Assert.Single(last.Items).RunId);
        Assert.Null(last.Next);
    }

    [Fact]
    [Trait("Case", "WF44")]
    public async Task A_million_stored_runs_filter_by_one_and_two_attributes_within_the_budget_through_the_attribute_index()
    {
        await using var f = await DriverFixture.StartAsync("sqwfattrscale_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = WorkflowSuite.Host(f, scripts);
        await w.StartAsync();
        var session = w.Services.GetRequiredService<IManagementSession>();
        var template = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"wait"}"""), Attributes: new Dictionary<string, string> { ["tenant"] = "acme", ["region"] = "eu" }), Ct)).RunId;
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, template, Ct).GetAwaiter().GetResult().Run.State == "waiting", WorkflowSuite.Long,
            "template waiting");

        using (var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False;Default Timeout=60"))
        {
            conn.Open();
            Column(conn, "PRAGMA busy_timeout = 60000");

            // A million copies of the waiting run, each a second older than the last, on 1,000 tenants and two regions.
            var columns = Column(conn, "SELECT name FROM pragma_table_info('runwick_wf_runs')");
            var select = string.Join(", ", columns.Select(c => c switch
            {
                "run_id" => "randomblob(16)",
                "business_id" => "'bulk-' || g.n",
                "created_at" => "r.created_at - g.n * 1000",
                _ => "r." + c,
            }));
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandTimeout = 600;
                cmd.CommandText = $"""
                    WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < @bulk)
                    INSERT INTO runwick_wf_runs ({string.Join(", ", columns)}) SELECT {select} FROM runwick_wf_runs AS r, g WHERE r.run_id = @run;
                    INSERT INTO runwick_wf_attributes (run_id, name, value)
                    SELECT run_id, 'tenant', 't' || (CAST(substr(business_id, 6) AS INTEGER) % @tenants) FROM runwick_wf_runs WHERE business_id LIKE 'bulk-%';
                    INSERT INTO runwick_wf_attributes (run_id, name, value)
                    SELECT run_id, 'region', 'r' || (CAST(substr(business_id, 6) AS INTEGER) / @tenants % 2) FROM runwick_wf_runs WHERE business_id LIKE 'bulk-%';
                    """;
                cmd.Parameters.AddWithValue("@bulk", Bulk);
                cmd.Parameters.AddWithValue("@tenants", Tenants);
                cmd.Parameters.AddWithValue("@run", template.ToByteArray(bigEndian: true));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            Column(conn, "ANALYZE");

            // The list's statement shape (SqliteWorkflowStore.Filter) reads the attribute index and never scans the whole run table.
            var plan = Column(conn, """
                EXPLAIN QUERY PLAN SELECT r.run_id FROM runwick_wf_runs AS r
                WHERE r.application = @app AND r.queue IN (SELECT value FROM json_each('["default"]'))
                  AND r.run_id IN (SELECT a.run_id FROM runwick_wf_attributes AS a WHERE a.name = 'tenant' AND a.value = 't7')
                  AND r.run_id IN (SELECT a.run_id FROM runwick_wf_attributes AS a WHERE a.name = 'region' AND a.value = 'r1')
                ORDER BY r.created_at DESC, r.run_id DESC LIMIT 51
                """, ("app", f.Application));
            Assert.Contains(plan, l => l.Contains("runwick_wf_attributes_value", StringComparison.Ordinal));
            Assert.DoesNotContain(plan, l => l.Trim() == "SCAN r");
        }

        var one = new Dictionary<string, string> { ["tenant"] = "t7" };
        var two = new Dictionary<string, string> { ["tenant"] = "t7", ["region"] = "r1" };
        const int PerTenant = Bulk / Tenants;

        // Exact answers, no budget refusal: a full first page, the counts, and every page of a filter walked to its end.
        var page = await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Limit: 200, Attributes: one), Ct);
        Assert.Equal(200, page.Items.Count);
        Assert.NotNull(page.Next);
        Assert.Equal(PerTenant, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Attributes: one), Ct)).Total);
        Assert.Equal(PerTenant / 2, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Attributes: two), Ct)).Total);
        var listed = 0;
        string? cursor = null;
        do
        {
            var p = await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Limit: 200, Cursor: cursor, Attributes: two), Ct);
            listed += p.Items.Count;
            cursor = p.Next;
        }
        while (cursor is not null);
        Assert.Equal(PerTenant / 2, listed);
        var compare = await session.CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.suite", new WorkflowCompareSide(Version: 1),
            new WorkflowCompareSide(Version: 1), Attributes: two), Ct);
        Assert.Equal((PerTenant / 2L, PerTenant / 2L), (compare.A.Runs, compare.B.Runs));

        Assert.Equal([template], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Attributes: new Dictionary<string, string> { ["tenant"] = "acme" }), Ct))
            .Items.Select(i => i.RunId));
        var elsewhere = new ManagementCaller(new ManagementActor("elsewhere@example.test", null, "test"),
            [new ManagementGrant(ManagementPermissions.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { "elsewhere" })]);
        Assert.Empty((await session.ListWorkflowsAsync(elsewhere, new WorkflowListQuery(Attributes: one), Ct)).Items);
        Assert.Equal(0, (await session.GetWorkflowStatsAsync(elsewhere, new WorkflowStatsQuery(Attributes: two), Ct)).Total);
    }
}
