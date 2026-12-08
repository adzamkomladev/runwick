using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Postgres.Store;
using Runwick.Protocol;

namespace Runwick.Postgres.Tests;

/// <summary>
/// G1 steady-kills 500/s: a management read failed with Npgsql's "Received unexpected backend message DataRow", a
/// client/server protocol desync on a work-pool connection. This hammers that pool from every path that shares it: plain
/// single adds (dispatch_one_v1, COMMIT in the trip), management reads of several SQL shapes, and many distinct batches,
/// all with random cancellations. Opt-in: runs only when
/// RUNWICK_DESYNC_SECONDS is set (the run length in seconds).
/// </summary>
public sealed class ProtocolDesyncStressTests
{
    [Fact]
    public async Task A_failed_insert_does_not_corrupt_the_next_result_on_the_same_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await DriverFixture.StartAsync("prepared_rollback");
        var client = await fixture.OpenClient(configure: r => TestJobs.Register(r));
        var sources = client.Services.GetRequiredService<PgDataSources>();
        await using var connection = await sources.For(PgLane.Background).OpenConnectionAsync(ct);
        await using (var setup = new NpgsqlCommand("CREATE TEMP TABLE protocol_probe (id int GENERATED ALWAYS AS IDENTITY, value varchar(5))", connection))
        {
            await setup.ExecuteNonQueryAsync(ct);
        }

        const string insert = "INSERT INTO protocol_probe(value) VALUES ($1) RETURNING id";
        // The second execution used to auto-prepare this statement on the work pool.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var rejected = new NpgsqlCommand(insert, connection, transaction);
            rejected.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "long value" });
            var error = await Assert.ThrowsAsync<PostgresException>(() => rejected.ExecuteScalarAsync(ct));
            Assert.Equal("22001", error.SqlState);
            await transaction.RollbackAsync(ct);
        }

        await using var valid = new NpgsqlCommand(insert, connection);
        valid.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "short" });
        Assert.True(Assert.IsType<int>(await valid.ExecuteScalarAsync(ct)) > 0);
    }

    static bool IsDesync(Exception ex)
    {
        var text = ex.ToString();
        return text.Contains("unexpected backend message", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Please file a bug", StringComparison.Ordinal)
            || text.Contains("prepared statement", StringComparison.OrdinalIgnoreCase)
            || HasSqlState(ex, "26000") // prepared statement does not exist
            || HasSqlState(ex, "42P05"); // prepared statement already exists
    }

    // A bare "26000" text match hit a GUID in an ordinary message; match the server's SQLSTATE instead.
    static bool HasSqlState(Exception? ex, string state)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is PostgresException pg && pg.SqlState == state || ex is AggregateException agg && agg.InnerExceptions.Any(e => HasSqlState(e, state)))
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    [Trait("Category", "Load")]
    public async Task Work_pool_never_desyncs_under_adds_reads_slot_churn_and_cancellations()
    {
        if (!double.TryParse(Environment.GetEnvironmentVariable("RUNWICK_DESYNC_SECONDS"), out var seconds) || seconds <= 0)
        {
            Assert.Skip("set RUNWICK_DESYNC_SECONDS to run");
        }

        await using var f = await DriverFixture.StartAsync("desync_" + Guid.NewGuid().ToString("N")[..8]);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        var store = c.Services.GetRequiredService<PgStore>();
        var sources = c.Services.GetRequiredService<PgDataSources>();
        var desyncs = new ConcurrentQueue<string>();
        var counts = new ConcurrentDictionary<string, int>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));

        // Half the calls get a token that fires within a few milliseconds, mid-trip.
        CancellationTokenSource Token() => Random.Shared.Next(2) == 0
            ? new CancellationTokenSource(TimeSpan.FromMilliseconds(Random.Shared.Next(0, 4)))
            : new CancellationTokenSource();

        async Task Loop(string name, Func<CancellationToken, Task> body)
        {
            while (!stop.IsCancellationRequested)
            {
                using var cts = Token();
                try
                {
                    await body(cts.Token);
                    counts.AddOrUpdate(name + ":ok", 1, (_, n) => n + 1);
                }
                catch (Exception ex) when (IsDesync(ex))
                {
                    desyncs.Enqueue(name + ": " + ex);
                }
                catch (Exception ex)
                {
                    counts.AddOrUpdate(name + ":" + ex.GetType().Name, 1, (_, n) => n + 1);
                }
            }
        }

        var i = 0;
        Task Add(CancellationToken ct) => c.Dispatcher.DispatchAsync(new PingJob("d" + Interlocked.Increment(ref i)), cancellationToken: ct);

        Task Read(CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            var shape = Random.Shared.Next(4);
            return shape switch
            {
                0 => store.GetJobStatsAsync(c.Application, new JobStatsFilter(now.AddMinutes(-5), now.AddMinutes(1), 6, null, null, null, null, false), ct),
                1 => store.GetJobStatsAsync(c.Application, new JobStatsFilter(now.AddMinutes(-5), now.AddMinutes(1), 6, "default", "test.ping", null, null, true), ct),
                2 => store.ListJobsAsync(c.Application, null, new JobListFilter(null, null, null, now.AddMinutes(-5), now.AddMinutes(1)), null, 50, ct),
                _ => store.ListJobsAsync(c.Application, ["default"], new JobListFilter("default", "succeeded", "test.ping", now.AddMinutes(-5), now.AddMinutes(1)),
                    null, 50, ct),
            };
        }

        // Vary the result shape across 80 statements, including SET commands that return no rows.
        async Task Churn(CancellationToken ct)
        {
            var conn = await sources.For(PgLane.Background).OpenConnectionAsync(ct);
            await using (conn)
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                for (var round = 0; round < 2; round++)
                {
                    for (var n = 0; n < 80; n++)
                    {
                        using var batch = new NpgsqlBatch(conn, tx);
                        batch.BatchCommands.Add(new NpgsqlBatchCommand(n % 2 == 0 ? $"SET LOCAL jit_above_cost = {100_000 + n}" : $"SELECT {n}::int, clock_timestamp()"));
                        batch.BatchCommands.Add(new NpgsqlBatchCommand($"SELECT {1000 + n}::int"));
                        await using var reader = await batch.ExecuteReaderAsync(ct);
                        do
                        {
                            while (await reader.ReadAsync(ct))
                            {
                            }
                        }
                        while (await reader.NextResultAsync(ct));
                    }
                }
            }
        }

        // Keep finishing jobs so reads see every state and the plan guard sees tables grow.
        async Task Work(CancellationToken ct)
        {
            var reserved = await c.ReserveAsync();
            if (reserved.Status == StoreStatus.Applied)
            {
                var lease = reserved.Value!.Lease.Handle;
                await c.BeginAsync(lease);
                await c.FinishAsync(lease, AttemptOutcome.Succeeded);
            }
        }

        await Task.WhenAll(
        [
            .. Enumerable.Range(0, 6).Select(_ => Task.Run(() => Loop("add", Add))),
            .. Enumerable.Range(0, 3).Select(_ => Task.Run(() => Loop("read", Read))),
            .. Enumerable.Range(0, 2).Select(_ => Task.Run(() => Loop("churn", Churn))),
            Task.Run(() => Loop("work", Work)),
        ]);

        var summary = string.Join(", ", counts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        Assert.True(desyncs.IsEmpty, $"{desyncs.Count} desync(s) [{summary}]:\n" + string.Join("\n---\n", desyncs.Take(3)));
        Assert.True(counts.GetValueOrDefault("add:ok") > 0 && counts.GetValueOrDefault("read:ok") > 0, summary);
    }
}
