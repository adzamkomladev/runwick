using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using static Runwick.Postgres.Tests.DispatchSupport;

namespace Runwick.Postgres.Tests;

/// <summary>
/// Stage 7 row 12 (04 Changes 2026-12-06): <c>PostgresOptions.AsynchronousCommitForAdds</c> makes the driver-owned add
/// transactions commit with <c>synchronous_commit = off</c>, and nothing else. A test trigger on <c>runwick.jobs</c> records
/// the setting each insert (an add) and update (a claim or a finish) ran under, read inside the store's own transaction.
/// </summary>
public sealed class AsynchronousCommitTests
{
    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    const string Probe = """
        CREATE TABLE public.commit_probe (op text NOT NULL, setting text NOT NULL);
        CREATE FUNCTION public.commit_probe_record() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
        BEGIN
            INSERT INTO public.commit_probe VALUES (TG_OP, current_setting('synchronous_commit'));
            RETURN NULL;
        END $$;
        CREATE TRIGGER commit_probe AFTER INSERT OR UPDATE ON runwick.jobs FOR EACH ROW EXECUTE FUNCTION public.commit_probe_record();
        """;

    static async Task<(DriverFixture F, TestClient C, string ServerDefault)> StartAsync(string name, bool asyncAdds)
    {
        var f = await DriverFixture.StartAsync(Ns(name));
        var c = await f.OpenClient(configure: r => TestJobs.Register(r), postgres: o => o.AsynchronousCommitForAdds = asyncAdds);
        await f.ExecAsync(Probe);
        var serverDefault = (await TextAsync(f, "SELECT current_setting('synchronous_commit')"))[0];
        return (f, c, serverDefault);
    }

    /// <summary>One single add (dispatch_one_v1, COMMIT in the trip), one batch (dispatch_v4), then claim and finish all three.</summary>
    static async Task AddClaimFinishAsync(TestClient c)
    {
        await c.Dispatcher.DispatchAsync(new PingJob("one"), cancellationToken: Ct);
        await c.Dispatcher.DispatchManyAsync([new BatchDispatchItem(new PingJob("a")), new BatchDispatchItem(new PingJob("b"))], cancellationToken: Ct);
        var claimed = await c.ReserveAndBeginAsync(3);
        Assert.Equal(StoreStatus.Applied, claimed.Status);
        var leases = claimed.Value!.Outcomes.Select(o => o.Begun!.Lease.Handle).ToList();
        Assert.Equal(3, leases.Count);
        var finished = await c.FinishManyAsync([.. leases.Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded))]);
        Assert.Equal(StoreStatus.Applied, finished.Status);
    }

    static Task<List<string>> SettingsAsync(DriverFixture f, string op) =>
        TextAsync(f, "SELECT DISTINCT setting FROM public.commit_probe WHERE op = @op", ("op", op));

    [Fact]
    [Trait("Category", "Pure")]
    [Trait("Item", "S7-1B-12")]
    public void Asynchronous_commit_for_adds_is_off_by_default() => Assert.False(new PostgresOptions().AsynchronousCommitForAdds);

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Item", "S7-1B-12")]
    public async Task With_the_option_adds_commit_asynchronously_and_claims_and_finishes_do_not()
    {
        var (f, c, serverDefault) = await StartAsync("acommit1", asyncAdds: true);
        await using var _ = f;
        Assert.NotEqual("off", serverDefault);

        await AddClaimFinishAsync(c);

        Assert.Equal(3, await f.CountAsync("SELECT count(*) FROM public.commit_probe WHERE op = 'INSERT'"));
        Assert.Equal(["off"], await SettingsAsync(f, "INSERT"));
        Assert.Equal([serverDefault], await SettingsAsync(f, "UPDATE"));
        Assert.Equal(AcknowledgementProfiles.PostgresAsynchronousCommitAdds, c.Store.AcknowledgementProfile);
    }

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Item", "S7-1B-12")]
    public async Task With_the_option_an_add_on_the_callers_transaction_keeps_the_callers_setting()
    {
        var (f, c, serverDefault) = await StartAsync("acommit2", asyncAdds: true);
        await using var _ = f;

        await using (var conn = await OpenBusinessAsync(f))
        await using (var tx = await conn.BeginTransactionAsync(Ct))
        {
            await Staging(c).StageAsync(new PingJob("staged"), tx);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal([serverDefault], await SettingsAsync(f, "INSERT"));
    }

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Item", "S7-1B-12")]
    public async Task By_default_every_call_runs_at_the_server_setting()
    {
        var (f, c, serverDefault) = await StartAsync("acommit3", asyncAdds: false);
        await using var _ = f;

        await AddClaimFinishAsync(c);

        Assert.Equal([serverDefault], await TextAsync(f, "SELECT DISTINCT setting FROM public.commit_probe"));
        Assert.Equal(AcknowledgementProfiles.PostgresSynchronousCommit, c.Store.AcknowledgementProfile);
    }
}
