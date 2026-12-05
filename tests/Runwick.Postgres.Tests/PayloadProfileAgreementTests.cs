using Npgsql;
using Runwick.Harness.Store;
using Runwick.Postgres.Migrations;

namespace Runwick.Postgres.Tests;

/// <summary>
/// Stage 7 row 5 (c): <c>job_payloads</c> is insert-only with no key, no trigger and no profile columns. The serializer profile
/// is stored on <c>jobs</c> only, so a payload cannot disagree with its job's profile; the payload is found through a plain index.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "PG-INDEX")]
public sealed class PayloadProfileAgreementTests
{
    [Fact]
    public async Task Payload_table_has_no_key_trigger_or_profile_copy()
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
                SELECT (SELECT count(*) FROM pg_constraint WHERE conrelid = 'runwick.job_payloads'::regclass AND contype IN ('p', 'u', 'f'))
                     + (SELECT count(*) FROM pg_trigger WHERE tgrelid IN ('runwick.job_payloads'::regclass, 'runwick.jobs'::regclass)
                        AND tgname IN ('job_payloads_profile_insert', 'job_payloads_profile_update', 'jobs_profile_fixed'))
                     + (SELECT count(*) FROM information_schema.columns
                        WHERE table_schema = 'runwick' AND table_name = 'job_payloads' AND column_name LIKE 'serializer_profile%')
                     + (SELECT count(*) FROM pg_indexes WHERE schemaname = 'runwick' AND indexname = 'job_payloads_job') - 1
                """, conn);
            Assert.Equal(0L, (long)(await c.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        }
        finally
        {
            await server.DropDatabaseAsync(db);
        }
    }
}
