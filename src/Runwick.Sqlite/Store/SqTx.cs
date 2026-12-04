using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Runwick.Protocol;

namespace Runwick.Sqlite.Store;

/// <summary>
/// An operation's open write transaction (20 §4.1): the connection, fault hooks and the decision time read after
/// <c>BEGIN IMMEDIATE</c>. Everything runs synchronously on the thread that owns the connection.
/// </summary>
internal sealed class SqTx(SqliteConnection connection, SqliteTransaction? transaction, SqOp op, IFaultInjector faults, CancellationToken ct)
{
    // The store's own connections run without a SqliteTransaction (raw BEGIN); a caller's connection (staging) is not ours to cache on.
    readonly SqCommands? _commands = transaction is null ? SqCommands.For(connection) : null;
    int _mutations;

    public SqliteConnection Connection => connection;

    public SqliteTransaction? Transaction => transaction;

    public SqOp Op => op;

    public string Application => op.Application;

    public CancellationToken Ct => ct;

    /// <summary>Decision time: ms floor of the clock read after the write lock (20 §4.1 step 3).</summary>
    public DateTimeOffset Now { get; set; }

    /// <summary>Hints to send once this write transaction has committed (driver-owned runs only; never on replay or rollback).</summary>
    public List<Action> AfterCommit { get; } = [];

    /// <summary>RegisterApplication's gate inserted the application row in this transaction.</summary>
    public bool ApplicationSeeded { get; set; }

    /// <summary>The unfloored clock read (for the NotAfter comparison).</summary>
    public DateTimeOffset Clock { get; set; }

    /// <summary>
    /// A command on this transaction with <c>@application</c> bound: the connection's compiled command for this constant text.
    /// Run it before asking for the same text again.
    /// </summary>
    public SqliteCommand Sql(string sql)
    {
        if (_commands is null)
        {
            return SqlUncached(sql);
        }

        var cmd = _commands.Get(sql);
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("@application", op.Application);
        return cmd;
    }

    /// <summary>A new command, disposed after use, for SQL built at run time (IN lists, filters) that must not fill the cache.</summary>
    public SqliteCommand SqlUncached(string sql = "")
    {
        var cmd = _commands?.Uncached() ?? connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@application", op.Application);
        return cmd;
    }

    /// <summary>Lists longer than this run uncached, so each list-shaped statement keeps at most this many compiled texts per connection.</summary>
    public const int MaxCachedListItems = 128;

    /// <summary>
    /// A command for SQL built from lists (positional names, so the text depends only on the counts): <paramref name="build"/>
    /// writes the text and binds the values on a scratch command; the compiled command for that text is used when
    /// <paramref name="count"/>, the longest list, is at most <see cref="MaxCachedListItems"/>.
    /// </summary>
    public SqliteCommand SqlList(int count, Func<SqliteCommand, string> build)
    {
        using var scratch = new SqliteCommand();
        var sql = build(scratch);
        SqliteParameter[] values = [.. scratch.Parameters.Cast<SqliteParameter>()];
        scratch.Parameters.Clear();
        var cmd = count <= MaxCachedListItems ? Sql(sql) : SqlUncached(sql);
        cmd.Parameters.AddRange(values);
        return cmd;
    }

    /// <summary>A fault point (07 §2.3); a planned Barrier or Delay holds this thread, as a server function would hold its backend.</summary>
    public void Fault(FaultPoint point, int step = 0)
    {
        var pending = faults.OnAsync(new FaultContext(point, op.Operation, op.CommandId, op.Application, step), ct);
        if (!pending.IsCompletedSuccessfully)
        {
            pending.AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>The decision time is read once after the lock; this only reports whether the command is still in time.</summary>
    public bool Decide() => Clock < op.NotAfter;

    public int Exec(SqliteCommand cmd, bool mutation = true)
    {
        try
        {
            BeforeMutation(mutation);
            ct.ThrowIfCancellationRequested();
            var n = cmd.ExecuteNonQuery();
            AfterMutation(mutation);
            return n;
        }
        finally
        {
            SqCommands.Release(cmd);
        }
    }

    public List<T> Query<T>(SqliteCommand cmd, Func<SqliteDataReader, T> map, bool mutation = false)
    {
        try
        {
            BeforeMutation(mutation);
            ct.ThrowIfCancellationRequested();
            var list = new List<T>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    list.Add(map(reader));
                }
            }

            AfterMutation(mutation);
            return list;
        }
        finally
        {
            SqCommands.Release(cmd);
        }
    }

    /// <summary>The first row mapped, or default when there is none.</summary>
    public T? One<T>(SqliteCommand cmd, Func<SqliteDataReader, T> map, bool mutation = false)
    {
        var rows = Query(cmd, map, mutation);
        return rows.Count == 0 ? default : rows[0];
    }

    public long Count(SqliteCommand cmd)
    {
        try
        {
            return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            SqCommands.Release(cmd);
        }
    }

    /// <summary>Runs constant statements without fault points or results (savepoints).</summary>
    public void Raw(string sql)
    {
        var cmd = _commands?.Get(sql) ?? connection.CreateCommand();
        try
        {
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        finally
        {
            SqCommands.Release(cmd);
        }
    }

    /// <summary>Fires <c>BeforeFirstMutation</c> once, before the first mutation (as PgTx).</summary>
    public void BeforeMutation(bool mutation = true)
    {
        if (mutation && _mutations == 0)
        {
            Fault(FaultPoint.BeforeFirstMutation);
        }
    }

    public void AfterMutation(bool mutation = true)
    {
        if (mutation)
        {
            Fault(FaultPoint.AfterMutation, ++_mutations);
        }
    }

    public StoreReply<T> Reject<T>(StoreStatus status, string code, Guid? conflictingJobId = null, Guid? blockedScope = null,
        CandidateCursor? resumeAfter = null, string? detail = null) where T : class =>
        StoreReply<T>.NoEffect(status, new StoreError(code, null, conflictingJobId, blockedScope, resumeAfter, detail), Now);
}

/// <summary>
/// One compiled command per constant SQL text per connection. Microsoft.Data.Sqlite keeps a command's prepared statements
/// while its text and connection are unchanged and only rebinds parameters, so reuse skips <c>sqlite3_prepare_v2</c>.
/// Only the connection's own thread uses it; closing the connection disposes the commands (SqliteConnection.Close).
/// </summary>
internal sealed class SqCommands
{
    static readonly ConditionalWeakTable<SqliteConnection, SqCommands> ByConnection = new();

    readonly SqliteConnection _connection;
    readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);

    SqCommands(SqliteConnection connection) => _connection = connection;

    public static SqCommands For(SqliteConnection connection) => ByConnection.GetValue(connection, c => new SqCommands(c));

    /// <summary>Commands created so far: one per distinct text.</summary>
    public int Created => _commands.Count;

    public IEnumerable<string> Texts => _commands.Keys;

    /// <summary>Statements compiled through this cache: cached commands created plus uncached commands handed out.</summary>
    public int Compiled { get; private set; }

    /// <summary>A new command, disposed after use (counted in <see cref="Compiled"/>).</summary>
    public SqliteCommand Uncached()
    {
        Compiled++;
        return _connection.CreateCommand();
    }

    /// <summary>The connection's command for <paramref name="sql"/>, with no parameters.</summary>
    public SqliteCommand Get(string sql)
    {
        if (!_commands.TryGetValue(sql, out var cmd))
        {
            cmd = new Cached { Connection = _connection, CommandTimeout = _connection.DefaultTimeout, CommandText = sql };
            _commands.Add(sql, cmd);
            Compiled++;
        }

        cmd.Parameters.Clear();
        return cmd;
    }

    /// <summary>After use: a cached command lets go of its parameter values; any other command is disposed.</summary>
    public static void Release(SqliteCommand cmd)
    {
        if (cmd is Cached)
        {
            cmd.Parameters.Clear();
        }
        else
        {
            cmd.Dispose();
        }
    }

    sealed class Cached : SqliteCommand;
}
