using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Runwick;
using Runwick.Outbox;
using Runwick.Outbox.Postgres;
using Runwick.Outbox.Sqlite;

internal sealed class NativeOutbox(string connectionString, bool postgres)
{
    public static async Task<NativeOutbox> InstallAsync(IServiceCollection services, DirectoryInfo directory, bool postgres)
    {
        if (postgres)
        {
            var connection = Environment.GetEnvironmentVariable("RUNWICK_AOT_POSTGRES")
                ?? throw new InvalidOperationException("Set RUNWICK_AOT_POSTGRES.");
            await PostgresOutboxSchema.InstallAsync(connection);
            services.AddRunwickPostgresOutbox(connection);
            return new(connection, true);
        }

        var file = $"Data Source={directory.FullName}/outbox.db;Pooling=False";
        await SqliteOutboxSchema.InstallAsync(file);
        services.AddRunwickSqliteOutbox(file);
        return new(file, false);
    }

    public async Task StageAsync(IServiceProvider services, Greeting job, WorkflowStartIntent intent, CancellationToken ct)
    {
        await using DbConnection connection = postgres ? new NpgsqlConnection(connectionString) : new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        Task<StagedOutboxMessage> Stage<T>(T payload, DbTransaction transaction, OutboxStageOptions options) where T : class, IQueueJob =>
            postgres
                ? services.GetRequiredService<IPostgresOutbox>().StageAsync(payload, (NpgsqlTransaction)transaction, options, ct)
                : services.GetRequiredService<ISqliteOutbox>().StageAsync(payload, (SqliteTransaction)transaction, options, ct);

        var message = new OutboxStageOptions { MessageId = Guid.CreateVersion7() };
        await using (var rollback = await connection.BeginTransactionAsync(ct))
        {
            await Stage(job, rollback, message);
            await rollback.RollbackAsync(ct);
        }

        // Reuse the rolled-back ID and verify duplicate staging returns the original job.
        var start = new OutboxStageOptions { MessageId = Guid.CreateVersion7() };
        await using (var commit = await connection.BeginTransactionAsync(ct))
        {
            var first = await Stage(job, commit, message);
            var duplicate = await Stage(job, commit, message);
            if (first.Existing || !duplicate.Existing || duplicate.ProposedJobId != first.ProposedJobId)
            {
                throw new InvalidOperationException("Outbox rollback or duplicate detection failed.");
            }

            await Stage(intent, commit, start);
            await commit.CommitAsync(ct);
        }

        await using var check = connection.CreateCommand();
        var table = postgres ? "runwick_outbox.outbox_messages" : "runwick_outbox_messages";
        check.CommandText = $"SELECT COUNT(*) FROM {table} WHERE state = 'delivered' AND message_id IN (@job, @start)";
        foreach (var (key, id) in new[] { ("job", message.MessageId), ("start", start.MessageId) })
        {
            var param = check.CreateParameter();
            param.ParameterName = key;
            param.Value = postgres ? id!.Value : id!.Value.ToString("D");
            check.Parameters.Add(param);
        }

        while (await check.ExecuteScalarAsync(ct) is not 2L)
        {
            await Task.Delay(50, ct);
        }
    }
}
