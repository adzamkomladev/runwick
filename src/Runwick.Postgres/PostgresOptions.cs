namespace Runwick.Postgres;

/// <summary>PostgreSQL store options.</summary>
public sealed class PostgresOptions
{
    /// <summary>Schema holding Runwick's tables. Only <c>runwick</c> is supported in M2 (04 P-1).</summary>
    public string Schema { get; set; } = "runwick";

    /// <summary>
    /// Grouped producer admission (on by default; set to <c>false</c> to send every call alone). When every producer slot (<c>ProducerOptions.MaxConcurrentCalls</c>) is
    /// busy, plain <c>DispatchAsync</c> calls that would wait for a slot anyway are sent together: the next free slot carries up
    /// to 8 of them (at most 2 MiB) in one transaction. A caller that finds a slot free is sent at once, as without grouping,
    /// and nobody waits to collect company. Every call keeps its own operation ID, receipt, deadline and result. Calls with a
    /// uniqueness key, concurrency or rate scopes, batches and calls on your own transaction are never grouped.
    /// </summary>
    public bool GroupProducerAdmission { get; set; } = true;

    /// <summary>
    /// Asynchronous commit for adds (off by default). When <c>true</c>, the transactions that add jobs on Runwick's own
    /// connections (<c>DispatchAsync</c>, <c>DispatchManyAsync</c> and grouped adds) commit with PostgreSQL's
    /// <c>synchronous_commit = off</c>: the add returns before its WAL record is flushed to disk. If the PostgreSQL server or
    /// its machine crashes, adds acknowledged in roughly the last 3 × <c>wal_writer_delay</c> (about 200-600 ms by default)
    /// can be lost; a Runwick or client crash loses nothing, and data is never corrupted. Claims, finishes, management,
    /// schedules, the outbox and adds on your own transaction always keep the server's setting.
    /// </summary>
    public bool AsynchronousCommitForAdds { get; set; }
}
