using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Runwick.Dispatching;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Sqlite.Store;

namespace Runwick.Sqlite.Tests;

public sealed record EmptyJob : IQueueJob;

/// <summary>Stage 4 S1: the one-read claim payloads (SqliteOptions.OneReadClaimPayloads) give the same ReserveAndBegin replies and receipts as the per-job reads.</summary>
[Trait("Category", "Contract")]
public sealed class SqliteClaimPayloadTests
{
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static void Register(RunwickBuilder r)
    {
        TestJobs.Register(r);
        r.AddJob<EmptyJob>().Named("test.empty").ToQueue("default");
    }

    /// <summary>
    /// n ready jobs: payloads cycle through {} (2 bytes), small, 1 KiB and 64 KiB; every other job carries its own business metadata; each job gets its
    /// own creation time, and eligibility runs against job-ID order, so the claim order is the reverse of the job-ID order.
    /// </summary>
    internal static async Task<DriverFixture> SeedAsync(string name, int n)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var c = await f.OpenClient(configure: Register);
        var sizes = new[] { 0, 10, 1024, 65536 };
        await c.Dispatcher.DispatchManyAsync([.. Enumerable.Range(0, n).Select(i => new BatchDispatchItem(
            i % 4 == 0 ? new EmptyJob() : new PingJob(i + new string('x', sizes[i % 4])),
            i % 2 == 0 ? null : new DispatchOptions { Metadata = new Dictionary<string, string> { ["k"] = "v" + i, ["n"] = new string('m', i) } }))],
            cancellationToken: Ct);
        using var conn = Open(f.SqlitePath);
        Exec(conn, """
            UPDATE runwick_jobs SET
                eligible_at = eligible_at - 60000 - 10 * (SELECT count(*) FROM runwick_jobs AS o WHERE o.job_id < runwick_jobs.job_id),
                created_at = created_at - 120000 - 7 * (SELECT count(*) FROM runwick_jobs AS o WHERE o.job_id > runwick_jobs.job_id)
            """);
        return f;
    }

    internal static SqliteConnection Open(string path)
    {
        var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        return conn;
    }

    internal static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>A fresh fixture holding a copy of <paramref name="source"/>'s database (same application, jobs and IDs).</summary>
    internal static async Task<DriverFixture> CopyAsync(DriverFixture source)
    {
        var f = await DriverFixture.StartAsync("s1copy_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { f.SqlitePath, f.SqlitePath + "-wal", f.SqlitePath + "-shm" })
        {
            File.Delete(file);
        }

        using (var conn = Open(source.SqlitePath))
        {
            Exec(conn, $"VACUUM INTO '{f.SqlitePath.Replace("'", "''", StringComparison.Ordinal)}'");
        }

        using (var conn = Open(f.SqlitePath))
        {
            Exec(conn, "PRAGMA journal_mode = WAL");
        }

        return f;
    }

    internal static string Bytes(StoreReply<ClaimedJobs> reply) => JsonSerializer.Serialize(reply.Value);

    /// <summary>Replaces the values each command draws at random (worker ID, attempt IDs, ownership tokens) with their positions.</summary>
    internal static string Mask(string text, TestClient c, StoreReply<ClaimedJobs> reply)
    {
        text = text.Replace(c.WorkerInstanceId.ToString("D"), "worker", StringComparison.OrdinalIgnoreCase)
            .Replace(Convert.ToHexString(SqUuid.Bytes(c.WorkerInstanceId)), "worker", StringComparison.OrdinalIgnoreCase);
        var i = 0;
        foreach (var o in reply.Value!.Outcomes)
        {
            var h = o.Reserved!.Lease.Handle;
            text = text.Replace(h.AttemptId.ToString("D"), "attempt" + i, StringComparison.OrdinalIgnoreCase)
                .Replace(h.OwnershipToken.ToString("D"), "token" + i, StringComparison.OrdinalIgnoreCase)
                .Replace(Convert.ToHexString(SqUuid.Bytes(h.AttemptId)), "attempt" + i, StringComparison.OrdinalIgnoreCase)
                .Replace(Convert.ToHexString(SqUuid.Bytes(h.OwnershipToken)), "token" + i, StringComparison.OrdinalIgnoreCase);
            i++;
        }

        return text;
    }

    internal static string Receipt(DriverFixture f, Guid commandId)
    {
        using var conn = Open(f.SqlitePath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, result, decided_at, not_after FROM runwick_storage_commands WHERE command_id = @id";
        cmd.Parameters.AddWithValue("@id", SqUuid.Bytes(commandId));
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        return $"{r.GetString(0)}|{r.GetString(1)}|{r.GetInt64(2)}|{r.GetInt64(3)}";
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(IReserveAndBeginStore.MaxJobs)]
    public async Task Fresh_claims_from_identical_state_at_a_fixed_time_match_across_arms(int n)
    {
        await using var seed = await SeedAsync("s1arms", n);
        await using var fEach = await CopyAsync(seed);
        await using var fOne = await CopyAsync(seed);
        var at = DateTimeOffset.UtcNow.AddSeconds(5);
        var id = Guid.CreateVersion7();
        var notAfter = at.AddMinutes(1);

        async Task<(TestClient C, StoreReply<ClaimedJobs> Reply)> ClaimAsync(DriverFixture f, bool oneRead)
        {
            var c = await f.OpenClient(configure: Register, application: seed.Application, time: new FakeTimeProvider(at));
            c.Services.GetRequiredService<SqRunner>().Options.OneReadClaimPayloads = oneRead;
            return (c, await c.ReserveAndBeginAsync(n, commandId: id, notAfter: notAfter));
        }

        var (cEach, each) = await ClaimAsync(fEach, false);
        var (cOne, one) = await ClaimAsync(fOne, true);

        Assert.False(one.Replayed);
        Assert.Equal(n, one.Value!.Outcomes.Count(x => x.Status == StoreStatus.Applied));
        var bytes = one.Value.Outcomes.Select(x => SqUuid.Bytes(x.JobId)).ToList();
        Assert.Equal(bytes.OrderByDescending(x => x, Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b))), bytes);
        Assert.Equal(n, one.Value.Outcomes.Select(x => x.Reserved!.CreatedAt).Distinct().Count());
        Assert.Equal(n > 3, one.Value.Outcomes.Any(x => x.Reserved!.PayloadUtf8.Length > 65536));
        Assert.Equal(n > 1, one.Value.Outcomes.Any(x => x.Reserved!.BusinessMetadata.Count > 0));
        Assert.Equal(each.DecidedAt, one.DecidedAt);
        Assert.Equal(Mask(Bytes(each), cEach, each), Mask(Bytes(one), cOne, one));
        Assert.Equal(Mask(Receipt(fEach, id), cEach, each), Mask(Receipt(fOne, id), cOne, one));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(IReserveAndBeginStore.MaxJobs, false)]
    [InlineData(IReserveAndBeginStore.MaxJobs, true)]
    public async Task Fresh_claim_and_its_replays_match_on_both_paths(int n, bool oneReadFirst)
    {
        await using var f = await SeedAsync("s1fresh", n);
        var c = await f.OpenClient(configure: Register);
        var o = c.Services.GetRequiredService<SqRunner>().Options;
        var id = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.UtcNow.AddMinutes(1);

        o.OneReadClaimPayloads = oneReadFirst;
        var fresh = await c.ReserveAndBeginAsync(n, commandId: id, notAfter: notAfter);
        Assert.Equal(n, fresh.Value!.Outcomes.Count(x => x.Status == StoreStatus.Applied));

        foreach (var oneRead in new[] { !oneReadFirst, oneReadFirst })
        {
            o.OneReadClaimPayloads = oneRead;
            var replay = await c.ReserveAndBeginAsync(n, commandId: id, notAfter: notAfter);
            Assert.True(replay.Replayed);
            Assert.Equal(fresh.DecidedAt, replay.DecidedAt);
            Assert.Equal(Bytes(fresh), Bytes(replay));
        }
    }

    [Fact]
    public async Task Replay_after_a_lost_reply_matches_on_both_paths()
    {
        await using var f = await SeedAsync("s1lost", IReserveAndBeginStore.MaxJobs);
        var c = await f.OpenClient(configure: Register);
        var o = c.Services.GetRequiredService<SqRunner>().Options;
        var id = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.UtcNow.AddMinutes(1);
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(id));

        o.OneReadClaimPayloads = true;
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter));
        var viaOne = await c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);
        o.OneReadClaimPayloads = false;
        var viaEach = await c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);

        Assert.True(viaOne.Replayed);
        Assert.True(viaEach.Replayed);
        Assert.Equal(32, viaEach.Value!.Outcomes.Count(x => x.Status == StoreStatus.Applied));
        Assert.Equal(Bytes(viaEach), Bytes(viaOne));
    }
}
