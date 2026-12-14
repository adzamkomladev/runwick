using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Runwick.Redis.Store;
using StackExchange.Redis;

namespace Runwick.Harness.Store;

/// <summary>
/// The Redis form of <see cref="WorkflowSql"/>: an in-memory SQLite copy of the application's layout-4 workflow keys and job hashes
/// (22 §3.1) in the SQLite store's table shapes, so the shared bodies' assertion SQL reads Redis state unchanged. Only the columns
/// those bodies read are copied; an unknown column fails the query, so a new probe cannot silently pass. UUIDs are 16-byte
/// big-endian BLOBs and times Unix milliseconds, as in the SQLite store.
/// </summary>
internal static class RedisWorkflowRows
{
    const string Schema = """
        CREATE TABLE runwick_wf_runs (run_id BLOB, state TEXT, error_code TEXT, chain_depth INTEGER, successor_run_id BLOB, predecessor_run_id BLOB,
            parent_run_id BLOB, activation_job BLOB, cleanup_state TEXT, cleanup_error TEXT, abandon_reason TEXT, paused_at INTEGER, source_run_id BLOB,
            source_kind TEXT, source_step_id TEXT, generation INTEGER, result BLOB, compensation_state TEXT, compensation_error TEXT, prior_state TEXT,
            business_id TEXT);
        CREATE TABLE runwick_wf_steps (run_id BLOB, step_id TEXT, name TEXT, key TEXT, kind TEXT, state TEXT, attempts INTEGER, ordinal INTEGER,
            generation INTEGER, result BLOB);
        CREATE TABLE runwick_wf_step_attempts (run_id BLOB, step_id TEXT, attempt INTEGER, outcome TEXT);
        CREATE TABLE runwick_wf_waits (run_id BLOB, wait_id TEXT, kind TEXT, event_name TEXT, state TEXT, message_id TEXT, timer_job BLOB, due_at INTEGER,
            child_id BLOB);
        CREATE TABLE runwick_wf_inbox (run_id BLOB, seq INTEGER, message_id TEXT, event_name TEXT, consumed_by_wait TEXT);
        CREATE TABLE runwick_wf_bindings (run_id BLOB, business_id TEXT);
        CREATE TABLE runwick_wf_history (run_id BLOB, command_id BLOB, operation TEXT, resulting_revision INTEGER);
        CREATE TABLE runwick_wf_superseded (run_id BLOB, record_kind TEXT, record_id TEXT, data TEXT);
        CREATE TABLE runwick_wf_attributes (run_id BLOB, name TEXT, value TEXT);
        CREATE TABLE runwick_wf_child_jobs (job_id BLOB, run_id BLOB, wait_id TEXT);
        CREATE TABLE runwick_jobs (application TEXT, job_id BLOB, job_name TEXT, queue TEXT, state TEXT, generation INTEGER, revision INTEGER,
            eligible_at INTEGER, created_at INTEGER);
        CREATE TABLE runwick_job_attempts (application TEXT, job_id BLOB, attempt_id BLOB, outcome TEXT);
        """;

    static byte[] Uuid(string text) => Guid.Parse(text).ToByteArray(bigEndian: true);

    static object Uuid(JsonNode? node) => node is null ? DBNull.Value : Uuid((string)node!);

    static object Text(JsonNode? node) => node is null ? DBNull.Value : node.GetValueKind() == System.Text.Json.JsonValueKind.String ? (string)node! : node.ToJsonString();

    static object Ms(JsonNode? node) => node is null ? DBNull.Value : DateTimeOffset.Parse((string)node!, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    static object Bytes(JsonNode? node) => node is null ? DBNull.Value : Convert.FromBase64String((string)node!);

    /// <summary>A fresh in-memory copy of the application's workflow and job rows (the caller disposes it).</summary>
    public static async Task<SqliteConnection> MirrorAsync(string application)
    {
        var mux = await RedisServer.AdminAsync().ConfigureAwait(false);
        var db = mux.GetDatabase();
        var prefix = RxClient.KeyPrefix(application);
        var keys = new List<string>();
        await foreach (var k in mux.GetServer(mux.GetEndPoints()[0]).KeysAsync(db.Database, prefix + "*", 1000).ConfigureAwait(false))
        {
            keys.Add(((string)k!)[prefix.Length..]);
        }

        async Task<Dictionary<string, RedisValue>> Hash(string key) =>
            (await db.HashGetAllAsync(prefix + key).ConfigureAwait(false)).ToDictionary(e => (string)e.Name!, e => e.Value, StringComparer.Ordinal);

        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = Schema;
            ddl.ExecuteNonQuery();
        }

        void Insert(string table, params (string Column, object Value)[] values)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"INSERT INTO runwick_{table} ({string.Join(", ", values.Select(v => v.Column))}) VALUES ({string.Join(", ", values.Select((_, i) => "$p" + i))})";
            for (var i = 0; i < values.Length; i++)
            {
                cmd.Parameters.AddWithValue("$p" + i, values[i].Value);
            }

            cmd.ExecuteNonQuery();
        }

        // Runs: wf:<32 hex> (a doc field), and their record hashes wf:<run>:<part>.
        foreach (var key in keys.Where(k => k.Length == 35 && k.StartsWith("wf:", StringComparison.Ordinal) && Guid.TryParseExact(k[3..], "N", out _)))
        {
            var run = Guid.ParseExact(key[3..], "N").ToByteArray(bigEndian: true);
            var head = await Hash(key).ConfigureAwait(false);
            if (!head.TryGetValue("doc", out var docValue))
            {
                continue;
            }

            var d = JsonNode.Parse((string)docValue!)!;
            Insert("wf_runs", ("run_id", run), ("state", (string)d["State"]!), ("error_code", Text(d["ErrorCode"])), ("chain_depth", (int)d["ChainDepth"]!),
                ("successor_run_id", Uuid(d["SuccessorRun"])), ("predecessor_run_id", Uuid(d["PredecessorRun"])), ("parent_run_id", Uuid(d["ParentRun"])),
                ("activation_job", Uuid(d["ActivationJob"])), ("cleanup_state", Text(d["CleanupState"])), ("cleanup_error", Text(d["CleanupError"])),
                ("abandon_reason", Text(d["AbandonReason"])), ("paused_at", Ms(d["PausedAt"])), ("source_run_id", Uuid(d["SourceRun"])),
                ("source_kind", Text(d["SourceKind"])), ("source_step_id", Text(d["SourceStep"])), ("generation", (int)d["Generation"]!),
                ("result", head.TryGetValue("result", out var output) ? (byte[])output! : Bytes(d["Result"])),
                ("compensation_state", Text(d["CompensationState"])), ("compensation_error", Text(d["CompensationError"])),
                ("prior_state", Text(d["PriorState"])), ("business_id", Text(d["BusinessId"])));

            var results = await Hash(key + ":r").ConfigureAwait(false);
            foreach (var (_, v) in await Hash(key + ":s").ConfigureAwait(false))
            {
                var s = JsonNode.Parse((string)v!)!;
                var id = (string)s["StepId"]!;
                object result = s["HasResult"] is { } has && (bool)has! && results.TryGetValue(id, out var r) ? (byte[])r! : Bytes(s["Result"]);
                Insert("wf_steps", ("run_id", run), ("step_id", id), ("name", (string)s["Name"]!), ("key", Text(s["Key"])), ("kind", (string)s["Kind"]!),
                    ("state", (string)s["State"]!), ("attempts", (int)s["Attempts"]!), ("ordinal", (int)s["Ordinal"]!), ("generation", (int)s["Generation"]!),
                    ("result", result));
            }

            foreach (var (field, v) in await Hash(key + ":t").ConfigureAwait(false))
            {
                var a = JsonNode.Parse((string)v!)!;
                Insert("wf_step_attempts", ("run_id", run), ("step_id", field[..field.LastIndexOf('|')]), ("attempt", (int)a["Attempt"]!), ("outcome", Text(a["Outcome"])));
            }

            foreach (var (_, v) in await Hash(key + ":w").ConfigureAwait(false))
            {
                var w = JsonNode.Parse((string)v!)!;
                Insert("wf_waits", ("run_id", run), ("wait_id", (string)w["WaitId"]!), ("kind", (string)w["Kind"]!), ("event_name", Text(w["EventName"])),
                    ("state", (string)w["State"]!), ("message_id", Text(w["MessageId"])), ("timer_job", Uuid(w["TimerJob"])), ("due_at", Ms(w["DueAt"])),
                    ("child_id", Uuid(w["ChildId"])));
            }

            // Pending messages (:i) and consumed ones (:c, besides its m:<message ID> index fields).
            foreach (var part in new[] { ":i", ":c" })
            {
                foreach (var (field, v) in await Hash(key + part).ConfigureAwait(false))
                {
                    if (field.StartsWith("m:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var m = JsonNode.Parse((string)v!)!;
                    Insert("wf_inbox", ("run_id", run), ("seq", (long)m["Seq"]!), ("message_id", (string)m["MessageId"]!), ("event_name", Text(m["EventName"])),
                        ("consumed_by_wait", Text(m["ConsumedBy"])));
                }
            }

            foreach (var (_, v) in await Hash(key + ":h").ConfigureAwait(false))
            {
                var h = JsonNode.Parse((string)v!)!;
                Insert("wf_history", ("run_id", run), ("command_id", Uuid(h["commandId"])), ("operation", (string)h["operation"]!),
                    ("resulting_revision", (long)h["resultingRevision"]!));
            }

            foreach (var (_, v) in await Hash(key + ":x").ConfigureAwait(false))
            {
                // The superseded record's data is the whole step or wait record; the SQL stores reads it with lower-case keys.
                var x = JsonNode.Parse((string)v!)!;
                var data = new JsonObject();
                foreach (var (name, value) in JsonNode.Parse((string)x["Data"]!)!.AsObject())
                {
                    data[name.ToLowerInvariant()] = value?.DeepClone();
                }

                Insert("wf_superseded", ("run_id", run), ("record_kind", (string)x["Kind"]!), ("record_id", (string)x["RecordId"]!), ("data", data.ToJsonString()));
            }

            foreach (var (name, v) in await Hash(key + ":a").ConfigureAwait(false))
            {
                Insert("wf_attributes", ("run_id", run), ("name", name), ("value", (string)v!));
            }
        }

        // Bindings: field = <utf8 length of name>:<name><business ID>.
        foreach (var (field, v) in await Hash("wf:bind").ConfigureAwait(false))
        {
            var colon = field.IndexOf(':', StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(field[(colon + 1)..]);
            var length = int.Parse(field[..colon], CultureInfo.InvariantCulture);
            Insert("wf_bindings", ("run_id", Uuid(JsonNode.Parse((string)v!)!["RunId"])), ("business_id", Encoding.UTF8.GetString(bytes, length, bytes.Length - length)));
        }

        foreach (var (job, v) in await Hash("wf:kids").ConfigureAwait(false))
        {
            var link = (string)v!;
            Insert("wf_child_jobs", ("job_id", Guid.ParseExact(job, "N").ToByteArray(bigEndian: true)),
                ("run_id", Guid.ParseExact(link[..link.IndexOf('|', StringComparison.Ordinal)], "N").ToByteArray(bigEndian: true)),
                ("wait_id", link[(link.IndexOf('|', StringComparison.Ordinal) + 1)..]));
        }

        // Jobs: job:<32 hex>; a closed attempt is one packed field a:<attempt> = [gen, reservation, execution, worker, reserved, authorized,
        // finished, outcome, ...] (22 §3.2); an open attempt has no outcome yet.
        foreach (var key in keys.Where(k => k.Length == 36 && k.StartsWith("job:", StringComparison.Ordinal) && Guid.TryParseExact(k[4..], "N", out _)))
        {
            var j = await Hash(key).ConfigureAwait(false);
            if (!j.TryGetValue("state", out var state))
            {
                continue;
            }

            var id = Guid.ParseExact(key[4..], "N").ToByteArray(bigEndian: true);
            long L(string field) => j.TryGetValue(field, out var x) ? long.Parse((string)x!, CultureInfo.InvariantCulture) : 0;
            Insert("jobs", ("application", application), ("job_id", id), ("job_name", (string)j["name"]!), ("queue", (string)j["queue"]!), ("state", (string)state!),
                ("generation", L("gen")), ("revision", L("rev")), ("eligible_at", L("eligible")), ("created_at", L("created")));
            foreach (var (field, packed) in j.Where(p => p.Key.Length == 34 && p.Key.StartsWith("a:", StringComparison.Ordinal)))
            {
                Insert("job_attempts", ("application", application), ("job_id", id), ("attempt_id", Uuid(field[2..])),
                    ("outcome", Text(JsonNode.Parse((string)packed!)!.AsArray()[7])));
            }

            if (j.TryGetValue("attempt", out var open) && ((string)open!).Length > 0 && !j.ContainsKey("a:" + (string)open!))
            {
                Insert("job_attempts", ("application", application), ("job_id", id), ("attempt_id", Uuid((string)open!)), ("outcome", DBNull.Value));
            }
        }

        return conn;
    }

    /// <summary>
    /// The two due-time edits the recovery bodies make, applied to the wait records, the run's earliest due time and its overdue index
    /// member together (what a commit script keeps in step). Only these statement shapes are understood.
    /// </summary>
    public static async Task UpdateDueAsync(string application, string sql, (string Name, object Value)[] parameters)
    {
        var mux = await RedisServer.AdminAsync().ConfigureAwait(false);
        var db = mux.GetDatabase();
        var prefix = RxClient.KeyPrefix(application);
        var normalized = string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var runs = new List<string>();
        await foreach (var k in mux.GetServer(mux.GetEndPoints()[0]).KeysAsync(db.Database, prefix + "wf:*:w", 1000).ConfigureAwait(false))
        {
            if (((string)k!).Length == prefix.Length + 37 && Guid.TryParseExact(((string)k!)[(prefix.Length + 3)..^2], "N", out _))
            {
                runs.Add(((string)k!)[(prefix.Length + 3)..^2]);
            }
        }

        async Task<List<(string Run, string Field, JsonObject Wait)>> Due(IEnumerable<string> ids)
        {
            var list = new List<(string, string, JsonObject)>();
            foreach (var run in ids)
            {
                foreach (var e in await db.HashGetAllAsync(prefix + "wf:" + run + ":w").ConfigureAwait(false))
                {
                    var w = JsonNode.Parse((string)e.Value!)!.AsObject();
                    if (w["DueAt"] is not null)
                    {
                        list.Add((run, (string)e.Name!, w));
                    }
                }
            }

            return list;
        }

        List<(string Run, string Field, JsonObject Wait)> waits;
        DateTimeOffset to;
        switch (normalized)
        {
            case "UPDATE runwick.wf_waits SET due_at = @due WHERE due_at IS NOT NULL":
                waits = await Due(runs).ConfigureAwait(false);
                to = (DateTimeOffset)parameters.Single(p => p.Name == "due").Value;
                break;
            case "UPDATE runwick.wf_waits SET due_at = now() - @ago WHERE run_id = @r AND due_at IS NOT NULL":
                waits = await Due([((Guid)parameters.Single(p => p.Name == "r").Value).ToString("N")]).ConfigureAwait(false);
                to = DateTimeOffset.UtcNow - (TimeSpan)parameters.Single(p => p.Name == "ago").Value;
                break;
            default:
                throw new NotSupportedException("Redis workflow update not supported: " + sql);
        }

        static string T19(DateTimeOffset t) => t.UtcTicks.ToString("D19", CultureInfo.InvariantCulture);
        foreach (var group in waits.GroupBy(w => w.Run))
        {
            var runKey = prefix + "wf:" + group.Key;
            foreach (var (_, field, wait) in group)
            {
                if ((string?)wait["State"] == "open" && (string?)wait["Kind"] != "member")
                {
                    var suffix = "|" + group.Key + "|" + field;
                    var original = DateTimeOffset.Parse((string)wait["DueAt"]!, CultureInfo.InvariantCulture);
                    if (await db.SortedSetRemoveAsync(prefix + "wf:ix:timers", T19(original) + suffix).ConfigureAwait(false))
                    {
                        await db.SortedSetAddAsync(prefix + "wf:ix:timers", T19(to) + suffix, 0).ConfigureAwait(false);
                    }
                }

                wait["DueAt"] = to;
                await db.HashSetAsync(runKey + ":w", field, wait.ToJsonString()).ConfigureAwait(false);
            }

            var doc = JsonNode.Parse((string)(await db.HashGetAsync(runKey, "doc").ConfigureAwait(false))!)!.AsObject();
            if (doc["NextDueAt"] is { } old)
            {
                var queue = (string)doc["Queue"]!;
                doc["NextDueAt"] = to;
                await db.HashSetAsync(runKey, "doc", doc.ToJsonString()).ConfigureAwait(false);
                await db.SortedSetRemoveAsync(prefix + "wf:ix:due", T19(DateTimeOffset.Parse((string)old!, CultureInfo.InvariantCulture)) + "|" + queue + "|" + group.Key)
                    .ConfigureAwait(false);
                await db.SortedSetAddAsync(prefix + "wf:ix:due", T19(to) + "|" + queue + "|" + group.Key, 0).ConfigureAwait(false);
            }
        }
    }
}
