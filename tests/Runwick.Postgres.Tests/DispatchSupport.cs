using Npgsql;
using Runwick.Harness.Store;
using Runwick.Postgres.Store;
using Runwick.Protocol;
using Runwick.Serialization;

namespace Runwick.Postgres.Tests;

/// <summary>Store-level dispatch commands built from a <see cref="PreparedDispatch"/> with honest fingerprints.</summary>
internal static class DispatchSupport
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The prepared dispatch as a store command; a different command ID, NotAfter or application recomputes the
    /// digests exactly as Prepare would have, so the fingerprint is the one an honest client would send.
    /// </summary>
    public static StoreCommand<DispatchRequest> Command(PreparedDispatch p, Guid? commandId = null, DateTimeOffset? notAfter = null, string? application = null)
    {
        var id = commandId ?? p.OperationId.Value;
        var na = notAfter ?? p.NotAfter;
        var app = application ?? p.Application;
        var digests = id == p.OperationId.Value && na == p.NotAfter && app == p.Application
            ? p.Digests
            : Fingerprints.ForDispatch(p.StoreId, app, id, na.ToUnixTimeMilliseconds(), p.Intent);
        return new StoreCommand<DispatchRequest>(app, id, na, new DispatchRequest(new DispatchItem(p.Intent, p.Scopes, digests), p.StoreId, digests.Command));
    }

    public static Task<StoreReply<DispatchResult>> SendAsync(TestClient c, PreparedDispatch p, Guid? commandId = null, DateTimeOffset? notAfter = null) =>
        c.Store.DispatchAsync(Command(p, commandId, notAfter, c.Application), CancellationToken.None);

    public static IPostgresJobDispatcher Staging(TestClient c) =>
        (IPostgresJobDispatcher)c.Services.GetService(typeof(IPostgresJobDispatcher))!;

    public static async Task<NpgsqlConnection> OpenBusinessAsync(DriverFixture f, string identity = "app")
    {
        var conn = new NpgsqlConnection(f.ClientConnectionString(identity, "business"));
        await conn.OpenAsync();
        return conn;
    }

    public static async Task ExecAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql)
    {
        using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync();
    }

    public static Task<long> Jobs(DriverFixture f, string? application = null) =>
        f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE application = @a", ("a", application ?? f.Application));

    public static Task<long> Receipts(DriverFixture f, Guid commandId) =>
        f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE command_id = @c", ("c", commandId));

    /// <summary>
    /// Finish receipts, one per finish: a Finish/1's own row, or its item in the FinishMany/1 batch receipt that settled it
    /// (04 Changes 2026-12-05, receipts: one receipt per finish batch).
    /// </summary>
    public const string FinishReceiptsSql = """
        SELECT (SELECT count(*) FROM runwick.storage_commands WHERE operation = 'Finish')
             + (SELECT count(*) FROM runwick.storage_commands AS c, jsonb_object_keys(c.result -> 'items') AS k
                WHERE c.operation = 'FinishMany')
        """;

    /// <summary>The receipts that answer these command IDs: their own rows plus their items in FinishMany/1 batch receipts.</summary>
    public static Task<long> CommandReceipts(DriverFixture f, params Guid[] ids) =>
        f.CountAsync("""
            SELECT (SELECT count(*) FROM runwick.storage_commands WHERE command_id = ANY (@ids))
                 + (SELECT count(*) FROM runwick.storage_commands AS c, jsonb_object_keys(c.result -> 'items') AS k
                    WHERE c.operation = 'FinishMany' AND k::uuid = ANY (@ids))
            """, ("ids", ids));

    public static async Task<List<string>> TextAsync(DriverFixture f, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(f.AdminConnectionString);
        await conn.OpenAsync();
        using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(reader.IsDBNull(0) ? "" : Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        }

        return list;
    }

    /// <summary>Deadlock-freedom evidence: 40P01 rollbacks the runner observed (07 I-15, I-18).</summary>
    public static long Deadlocks(TestClient c) => ((PgRunner)c.Services.GetService(typeof(PgRunner))!).Deadlocks;

    /// <summary>Reserves and begins the next job; the queue must hold only the intended candidate first.</summary>
    public static async Task<LeaseHandle> RunAsync(TestClient c, Guid? expectJob = null)
    {
        var reserved = await c.ReserveAsync();
        Assert.Equal(StoreStatus.Applied, reserved.Status);
        if (expectJob is { } j)
        {
            Assert.Equal(j, reserved.Value!.Position.JobId);
        }

        var lease = reserved.Value!.Lease.Handle;
        Assert.Equal(StoreStatus.Applied, (await c.BeginAsync(lease)).Reply.Status);
        return lease;
    }

    public static async Task WithTimeout(Task task)
    {
        await task.WaitAsync(Wait);
    }

    public static async Task<T> WithTimeout<T>(Task<T> task) => await task.WaitAsync(Wait);
}
