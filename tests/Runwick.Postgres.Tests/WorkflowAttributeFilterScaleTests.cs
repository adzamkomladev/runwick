using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Postgres.Tests;

/// <summary>
/// WF44 at scale on PostgreSQL: with a million runs stored, list, stats and compare filtered by one and by two attributes answer
/// inside the management statement budget (1 s, never <c>query_budget_exceeded</c>), exactly, and through the attribute index
/// <c>wf_attributes_value_ix (name, value, run_id)</c> rather than a scan of the runs.
/// </summary>
[Trait("Category", "Load")]
[Trait("Item", "WF-B8")]
[Collection("PlanMeasurements")]
public sealed class WorkflowAttributeFilterScaleTests
{
    const int Bulk = 1_000_000, Tenants = 1_000;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", null, "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    [Fact]
    [Trait("Case", "WF44")]
    public async Task A_million_stored_runs_filter_by_one_and_two_attributes_within_the_budget_through_the_attribute_index()
    {
        await using var f = await DriverFixture.StartAsync("wfattrscale_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Postgres);
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = WorkflowSuite.Host(f, scripts);
        await w.StartAsync();
        var session = w.Services.GetRequiredService<IManagementSession>();
        var template = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"wait"}"""), Attributes: new Dictionary<string, string> { ["tenant"] = "acme", ["region"] = "eu" }), Ct)).RunId;
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, template, Ct).GetAwaiter().GetResult().Run.State == "waiting", WorkflowSuite.Long,
            "template waiting");

        // A million copies of the waiting run, each a second older than the last, on 1,000 tenants and two regions.
        await using (var conn = new NpgsqlConnection(f.AdminConnectionString))
        {
            await conn.OpenAsync(Ct);
            // Expanding (jsonb_populate_record(...)).* in the select list calls it once per column.
            // A lateral function scan builds the whole copy once per generated run.
            foreach (var (sql, expected) in new[]
            {
                ("""
                INSERT INTO runwick.wf_runs
                SELECT copy.* FROM runwick.wf_runs AS r CROSS JOIN generate_series(1, @bulk) AS g
                CROSS JOIN LATERAL jsonb_populate_record(r, jsonb_build_object('run_id', gen_random_uuid(), 'business_id', 'bulk-' || g,
                    'created_at', r.created_at - make_interval(secs => g))) AS copy
                WHERE r.run_id = @run
                """, Bulk),
                ("""
                INSERT INTO runwick.wf_attributes (run_id, name, value)
                SELECT run_id, 'tenant', 't' || (substr(business_id, 6)::integer % @tenants) FROM runwick.wf_runs WHERE business_id LIKE 'bulk-%'
                UNION ALL
                SELECT run_id, 'region', 'r' || (substr(business_id, 6)::integer / @tenants % 2) FROM runwick.wf_runs WHERE business_id LIKE 'bulk-%'
                """, 2 * Bulk),
                ("ANALYZE runwick.wf_runs", -1), ("ANALYZE runwick.wf_attributes", -1),
            })
            {
                await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 600 };
                cmd.Parameters.AddWithValue("bulk", Bulk);
                cmd.Parameters.AddWithValue("tenants", Tenants);
                cmd.Parameters.AddWithValue("run", template);
                var affected = await cmd.ExecuteNonQueryAsync(Ct);
                if (expected > 0)
                {
                    Assert.Equal(expected, affected);
                }
            }

            // The list's statement shape (PgWorkflowStore.Filter) reads the attribute index and never scans the runs.
            await using var explain = new NpgsqlCommand("""
                EXPLAIN SELECT r.run_id FROM runwick.wf_runs AS r
                WHERE r.application = @app AND r.queue = ANY(@queues)
                  AND r.run_id IN (SELECT a.run_id FROM runwick.wf_attributes AS a WHERE a.name = 'tenant' AND a.value = 't7')
                  AND r.run_id IN (SELECT a.run_id FROM runwick.wf_attributes AS a WHERE a.name = 'region' AND a.value = 'r1')
                ORDER BY r.created_at DESC, r.run_id DESC LIMIT 51
                """, conn);
            explain.Parameters.AddWithValue("app", f.Application);
            explain.Parameters.AddWithValue("queues", new[] { "default" });
            var plan = new List<string>();
            await using (var r = await explain.ExecuteReaderAsync(Ct))
            {
                while (await r.ReadAsync(Ct))
                {
                    plan.Add(r.GetString(0));
                }
            }

            Assert.Contains(plan, l => l.Contains("wf_attributes_value_ix", StringComparison.Ordinal));
            Assert.DoesNotContain(plan, l => l.Contains("Seq Scan on wf_runs", StringComparison.Ordinal));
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

        // The one run of a rare value, and nothing for a caller scoped to another queue.
        Assert.Equal([template], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Attributes: new Dictionary<string, string> { ["tenant"] = "acme" }), Ct))
            .Items.Select(i => i.RunId));
        var elsewhere = new ManagementCaller(new ManagementActor("elsewhere@example.test", null, "test"),
            [new ManagementGrant(ManagementPermissions.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { "elsewhere" })]);
        Assert.Empty((await session.ListWorkflowsAsync(elsewhere, new WorkflowListQuery(Attributes: one), Ct)).Items);
        Assert.Equal(0, (await session.GetWorkflowStatsAsync(elsewhere, new WorkflowStatsQuery(Attributes: two), Ct)).Total);
    }
}
