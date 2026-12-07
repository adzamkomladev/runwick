namespace Runwick;

/// <summary>The synchronous setting for connections to a SQLite WAL store.</summary>
public enum SqlitePersistence
{
    /// <summary>Acknowledges commits after syncing the WAL. The default.</summary>
    Full = 2,

    /// <summary>Acknowledges commits without a per-commit sync. A power loss can roll back recent commits.</summary>
    Normal = 1,
}

/// <summary>SQLite store options (20 §2.1, §10).</summary>
public sealed class SqliteOptions
{
    /// <summary>WAL durability. Opt in to <see cref="SqlitePersistence.Normal"/> to skip the sync on each commit.</summary>
    public SqlitePersistence Persistence { get; set; } = SqlitePersistence.Full;

    /// <summary>How long a write waits for another process's write lock, per transaction (100 ms – 30 s).</summary>
    public TimeSpan WriterBusyTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Reader threads, each with its own connection (1 – 8).</summary>
    public int ReaderThreads { get; set; } = 2;
}
