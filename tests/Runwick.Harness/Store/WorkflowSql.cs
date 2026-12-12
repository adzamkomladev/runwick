using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Runwick.Harness.Store;

/// <summary>
/// Assertion reads for the store-neutral workflow tests (tests/Runwick.Harness/Workflows): the SQL is written for PostgreSQL and
/// rewritten for SQLite (table prefix, casts, UUID text); on Redis it runs on an in-memory SQLite copy of the keys
/// (<see cref="RedisWorkflowRows"/>). Results are strings; a 16-byte UUID BLOB reads as its GUID text.
/// </summary>
internal static partial class WorkflowSql
{
    [GeneratedRegex(@"\brunwick\.(?!workflow\.)")]
    private static partial Regex Schema();

    [GeneratedRegex(@"([\w.]+_id)::text")]
    private static partial Regex UuidText();

    [GeneratedRegex(@"::\w+")]
    private static partial Regex Cast();

    [GeneratedRegex(@"convert_from\(([^,()]+), 'UTF8'\)")]
    private static partial Regex Utf8();

    /// <summary>PostgreSQL assertion SQL as SQLite SQL.</summary>
    public static string ForSqlite(string sql)
    {
        sql = Schema().Replace(sql, "runwick_");
        sql = UuidText().Replace(sql, m =>
        {
            var h = $"hex({m.Groups[1].Value})";
            return $"lower(substr({h}, 1, 8) || '-' || substr({h}, 9, 4) || '-' || substr({h}, 13, 4) || '-' || substr({h}, 17, 4) || '-' || substr({h}, 21))";
        });
        sql = Utf8().Replace(sql, "CAST($1 AS TEXT)");
        return Cast().Replace(sql, "");
    }

    public static async Task<List<string>> TextAsync(DriverFixture f, string sql, params (string Name, object Value)[] parameters)
    {
        if (f.Kind == StoreKind.Redis && sql.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal))
        {
            await RedisWorkflowRows.UpdateDueAsync(f.Application, sql, parameters).ConfigureAwait(false);
            return [];
        }

        if (f.Kind is StoreKind.Sqlite or StoreKind.Redis)
        {
            using var conn = f.Kind == StoreKind.Redis ? await RedisWorkflowRows.MirrorAsync(f.Application).ConfigureAwait(false)
                : new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False");
            if (f.Kind == StoreKind.Sqlite)
            {
                conn.Open();
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = ForSqlite(sql);
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue("@" + name, value is Guid g ? g.ToByteArray(bigEndian: true) : value);
            }

            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                rows.Add(reader.IsDBNull(0) ? "" : reader.GetValue(0) switch
                {
                    byte[] { Length: 16 } b => new Guid(b, bigEndian: true).ToString(),
                    var v => Convert.ToString(v, CultureInfo.InvariantCulture)!,
                });
            }

            return rows;
        }

        await using var pg = new NpgsqlConnection(f.AdminConnectionString);
        await pg.OpenAsync().ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, pg);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var list = new List<string>();
        await using var r = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await r.ReadAsync().ConfigureAwait(false))
        {
            list.Add(r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture)!);
        }

        return list;
    }

    public static async Task<long> CountAsync(DriverFixture f, string sql, params (string Name, object Value)[] parameters) => f.Kind == StoreKind.Redis
        ? long.Parse((await TextAsync(f, sql, parameters).ConfigureAwait(false)).Single(), CultureInfo.InvariantCulture)
        : await f.CountAsync(f.Kind == StoreKind.Sqlite ? ForSqlite(sql) : sql, parameters).ConfigureAwait(false);
}
