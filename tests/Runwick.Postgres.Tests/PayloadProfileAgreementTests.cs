using Npgsql;
using Runwick.Harness.Store;
using Runwick.Postgres.Migrations;

namespace Runwick.Postgres.Tests;

/// <summary>
/// Stage 7 row 5 (a/b): the payload and headers are columns of <c>jobs</c>; <c>job_payloads</c>, its key and the three profile
/// triggers are gone. The serializer profile is stored once, on the job row, so a payload cannot disagree with it.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "PG-INDEX")]
public sealed class PayloadProfileAgreementTests
{
    [Fact]
    public async Task Payload_lives_on_the_job_row_with_no_payload_table_or_trigger()
    {
        var server = await StoreServer.SharedAsync();
        var db = await server.CreateEmptyDatabaseAsync("pg_profile_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var cs = server.ConnectionStringFor(db, pooling: false);
            await RunwickPostgresMigrations.MigrateAsync(cs, TestContext.Current.CancellationToken);
            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var c = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM pg_class WHERE oid = to_regclass('runwick.job_payloads'))
                     + (SELECT count(*) FROM pg_trigger WHERE tgname IN ('job_payloads_profile_insert', 'job_payloads_profile_update', 'jobs_profile_fixed'))
                     + 2 - (SELECT count(*) FROM information_schema.columns
                            WHERE table_schema = 'runwick' AND table_name = 'jobs' AND column_name IN ('payload_utf8', 'headers'))
                """, conn);
            Assert.Equal(0L, (long)(await c.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }
}
