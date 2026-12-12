using Npgsql;
using Runwick.Postgres.Migrations;

namespace Runwick.Harness.Store;

/// <summary>
/// One PostgreSQL server per test assembly with a migrated template database <c>rw_template</c>;
/// each test gets <c>CREATE DATABASE rw_&lt;ns&gt; TEMPLATE rw_template</c> (07 §2.6).
/// </summary>
internal sealed class StoreServer
{
    static readonly SemaphoreSlim Gate = new(1, 1);
    static StoreServer? _shared;

    // Several test runs sharing one server (parallel worktrees) each set their own name, or they drop each other's template.
    static readonly string Template = Environment.GetEnvironmentVariable("RUNWICK_TEST_TEMPLATE") is { Length: > 0 } t ? t : "rw_template";

    StoreServer(TestDatabase database) => Database = database;

    public TestDatabase Database { get; }

    public static async Task<StoreServer> SharedAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_shared is null)
            {
                var db = await TestDatabase.SharedAsync().ConfigureAwait(false);
                var server = new StoreServer(db);
                await server.CreateTemplateAsync().ConfigureAwait(false);
                _shared = server;
            }

            return _shared;
        }
        finally
        {
            Gate.Release();
        }
    }

    public string ConnectionStringFor(string database, string applicationName = "rw:harness:admin", bool pooling = true) =>
        new NpgsqlConnectionStringBuilder(Database.ConnectionString)
        {
            Database = database,
            ApplicationName = applicationName,
            Pooling = pooling,
        }.ConnectionString;

    // Every test process that shares the server and template name (one per test project in a parallel `dotnet test`) remakes the
    // template once at its start. Without a lock across processes, one process dropped or half-built the template while another
    // copied it ("template database does not exist", "relation runwick.store_metadata does not exist"). The remake holds this
    // advisory lock (on the admin database) exclusively and every copy holds it shared.
    async Task<NpgsqlConnection> LockTemplateAsync(bool exclusive)
    {
        var conn = new NpgsqlConnection(ConnectionStringFor("postgres", pooling: false));
        try
        {
            await conn.OpenAsync().ConfigureAwait(false);
            using var cmd = new NpgsqlCommand(exclusive ? "SELECT pg_advisory_lock(hashtext(@k))" : "SELECT pg_advisory_lock_shared(hashtext(@k))", conn);
            cmd.Parameters.AddWithValue("k", "runwick-test-template:" + Template);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            return conn; // disposing the connection releases the lock
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    async Task CreateTemplateAsync()
    {
        var admin = await LockTemplateAsync(exclusive: true).ConfigureAwait(false);
        await using (admin.ConfigureAwait(false))
        {
            await ExecAsync(admin, $"""
                DO $$ BEGIN
                  IF EXISTS (SELECT 1 FROM pg_database WHERE datname = '{Template}') THEN
                    ALTER DATABASE {Template} WITH IS_TEMPLATE false ALLOW_CONNECTIONS true;
                  END IF;
                END $$
                """).ConfigureAwait(false);
            await ExecAsync(admin, $"DROP DATABASE IF EXISTS {Template} WITH (FORCE)").ConfigureAwait(false);
            await ExecAsync(admin, $"CREATE DATABASE {Template}").ConfigureAwait(false);
            // The template is the fault-hooks variant (04 §8.1, PF-05): server functions stop at planned fault points.
            await new PgMigrator(ConnectionStringFor(Template, pooling: false)) { FaultHooks = true }.RunAsync(CancellationToken.None).ConfigureAwait(false);
            await ExecAsync(admin, $"ALTER DATABASE {Template} WITH IS_TEMPLATE true ALLOW_CONNECTIONS false").ConfigureAwait(false);
        }
    }

    /// <summary>Creates <c>rw_&lt;ns&gt;</c> from the template and gives it a fresh store identity.</summary>
    public async Task<string> CreateDatabaseAsync(string ns)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(ns, "^[a-z0-9_]{1,40}$"))
        {
            throw new ArgumentException("Namespace must match [a-z0-9_]{1,40}.", nameof(ns));
        }

        var name = "rw_" + ns;
        var admin = await LockTemplateAsync(exclusive: false).ConfigureAwait(false);
        await using (admin.ConfigureAwait(false))
        {
            await ExecAsync(admin, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)").ConfigureAwait(false);
            await ExecAsync(admin, $"CREATE DATABASE {name} TEMPLATE {Template}").ConfigureAwait(false);
        }

        await ExecAsync(ConnectionStringFor(name, pooling: false),
            "UPDATE runwick.store_metadata SET store_id = gen_random_uuid() WHERE singleton_id = 1").ConfigureAwait(false);
        return name;
    }

    /// <summary>Creates an empty database (no Runwick schema) for migration tests.</summary>
    public async Task<string> CreateEmptyDatabaseAsync(string ns)
    {
        var name = "rw_" + ns;
        var admin = ConnectionStringFor("postgres", pooling: false);
        await ExecAsync(admin, $"DROP DATABASE IF EXISTS {name} WITH (FORCE)").ConfigureAwait(false);
        await ExecAsync(admin, $"CREATE DATABASE {name}").ConfigureAwait(false);
        return name;
    }

    public async Task DropDatabaseAsync(string name)
    {
        NpgsqlConnection.ClearAllPools();
        await ExecAsync(ConnectionStringFor("postgres", pooling: false), $"DROP DATABASE IF EXISTS {name} WITH (FORCE)").ConfigureAwait(false);
    }

    static async Task ExecAsync(NpgsqlConnection conn, string sql)
    {
        using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public static async Task ExecAsync(string connectionString, string sql)
    {
        var conn = new NpgsqlConnection(connectionString);
        await using (conn.ConfigureAwait(false))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }
}
