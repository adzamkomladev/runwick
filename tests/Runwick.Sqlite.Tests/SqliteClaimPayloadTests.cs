using System.Text.Json;
using Microsoft.Data.Sqlite;
using Runwick.Dispatching;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Sqlite.Store;

namespace Runwick.Sqlite.Tests;

public sealed record EmptyJob : IQueueJob;

/// <summary>Stage 4 S1: ReserveAndBegin reads every payload of a claim page in one keyed SELECT; each reply carries its own job's payload, metadata and creation time.</summary>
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
        var f = await DriverFixture.StartAsync("sqcopy_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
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

    /// <summary>Each Applied outcome carries exactly its own job's payload row and creation time, and the business metadata of its headers.</summary>
    internal static void AssertPayloadsMatchRows(DriverFixture f, StoreReply<ClaimedJobs> reply)
    {
        using var conn = Open(f.SqlitePath);
        foreach (var o in reply.Value!.Outcomes.Where(x => x.Status == StoreStatus.Applied))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT p.payload_utf8, p.headers, j.created_at FROM runwick_job_payloads AS p
                JOIN runwick_jobs AS j ON j.application = p.application AND j.job_id = p.job_id WHERE p.job_id = @id
                """;
            cmd.Parameters.AddWithValue("@id", SqUuid.Bytes(o.JobId));
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal((byte[])r[0], o.Reserved!.PayloadUtf8);
            Assert.Equal(r.GetInt64(2), o.Reserved.CreatedAt.ToUnixTimeMilliseconds());
            var headers = r.GetString(1);
            Assert.All(o.Reserved.BusinessMetadata, kv => Assert.Contains($"\"{kv.Value}\"", headers, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(IReserveAndBeginStore.MaxJobs)]
    public async Task Fresh_claim_carries_each_jobs_own_payload_and_its_replays_match(int n)
    {
        await using var f = await SeedAsync("s1fresh", n);
        var c = await f.OpenClient(configure: Register);
        var id = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.UtcNow.AddMinutes(1);

        var fresh = await c.ReserveAndBeginAsync(n, commandId: id, notAfter: notAfter);
        Assert.False(fresh.Replayed);
        Assert.Equal(n, fresh.Value!.Outcomes.Count(x => x.Status == StoreStatus.Applied));
        var bytes = fresh.Value.Outcomes.Select(x => SqUuid.Bytes(x.JobId)).ToList();
        Assert.Equal(bytes.OrderByDescending(x => x, Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b))), bytes);
        Assert.Equal(n, fresh.Value.Outcomes.Select(x => x.Reserved!.CreatedAt).Distinct().Count());
        Assert.Equal(n > 3, fresh.Value.Outcomes.Any(x => x.Reserved!.PayloadUtf8.Length > 65536));
        Assert.Equal(n > 1, fresh.Value.Outcomes.Any(x => x.Reserved!.BusinessMetadata.Count > 0));
        AssertPayloadsMatchRows(f, fresh);

        for (var i = 0; i < 2; i++)
        {
            var replay = await c.ReserveAndBeginAsync(n, commandId: id, notAfter: notAfter);
            Assert.True(replay.Replayed);
            Assert.Equal(fresh.DecidedAt, replay.DecidedAt);
            Assert.Equal(Bytes(fresh), Bytes(replay));
        }
    }

    [Fact]
    public async Task Replay_after_a_lost_reply_carries_each_jobs_own_payload()
    {
        await using var f = await SeedAsync("s1lost", IReserveAndBeginStore.MaxJobs);
        var c = await f.OpenClient(configure: Register);
        var id = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.UtcNow.AddMinutes(1);
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(id));

        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter));
        var first = await c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);
        var second = await c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);

        Assert.True(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(32, first.Value!.Outcomes.Count(x => x.Status == StoreStatus.Applied));
        AssertPayloadsMatchRows(f, first);
        Assert.Equal(Bytes(first), Bytes(second));
    }
}
