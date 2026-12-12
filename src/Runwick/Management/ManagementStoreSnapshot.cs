using System.Text.Json.Serialization;

namespace Runwick.Management;

[JsonConverter(typeof(JsonStringEnumConverter<StoreSnapshotStatus>))]
public enum StoreSnapshotStatus
{
    Available,
    Stale,
    Unavailable,
    Unsupported,
    PermissionDenied,
}

[JsonConverter(typeof(JsonStringEnumConverter<StoreSnapshotScope>))]
public enum StoreSnapshotScope
{
    Process,
    Application,
    Store,
    ProviderNode,
}

[JsonConverter(typeof(JsonStringEnumConverter<StoreReachability>))]
public enum StoreReachability
{
    Reachable,
    Unavailable,
    Unknown,
}

public sealed record StoreSnapshotFact<T>(StoreSnapshotScope Scope, StoreSnapshotStatus Status, T? Value) where T : class;

public sealed record StoreConnectionObservation(StoreSnapshotScope Scope, StoreReachability Status, string Reason);

[JsonConverter(typeof(JsonStringEnumConverter<StoreCheckStatus>))]
public enum StoreCheckStatus
{
    Reachable,
    Unavailable,
    Incompatible,
}

[JsonConverter(typeof(JsonStringEnumConverter<StoreCheckSource>))]
public enum StoreCheckSource
{
    HostCompatibilityCheck,
}

public sealed record StoreCheckObservation(StoreCheckSource Source, DateTimeOffset ObservedAt, StoreCheckStatus Status);

[JsonConverter(typeof(JsonStringEnumConverter<StoreTrendMetric>))]
public enum StoreTrendMetric
{
    SqliteWalBytes,
    PostgresLockWaits,
    RedisMemoryUsedBytes,
}

public sealed record StoreTrendSample(DateTimeOffset SampledAt, long? Value);

public sealed record StoreTrend(StoreTrendMetric Metric, StoreSnapshotScope Scope, IReadOnlyList<StoreTrendSample> Samples);

public sealed record StoreRoleObservation(StoreSnapshotScope Scope, RunwickRoleHealth Readiness);

public sealed record StoreApplicationObservation(string AdmissionMode, int RequiredProtocolEpoch, bool SupportsRequirements);

public sealed record StoreIdentityObservation(Guid StoreId, long SchemaRevision, int ProtocolEpoch, string MigrationMode);

public sealed record StoreProfileObservation(string Profile, StoreSnapshotStatus Verification);

public sealed record StoreByteCount(long Bytes);

public sealed record SqliteWriterCounters(long Commits, long BusyConflicts);

public sealed record SqliteStoreDiagnostics(
    StoreSnapshotFact<StoreByteCount> DatabaseFile,
    StoreSnapshotFact<StoreByteCount> WalFile,
    StoreSnapshotFact<SqliteWriterCounters> Writer);

internal interface ISqliteStoreDiagnosticsSource
{
    SqliteStoreDiagnostics ObserveDiagnostics();
}

public sealed record PostgresSessionCount(int ConnectedSessions);

public sealed record PostgresLockWaitCount(long SessionsWaiting);

public sealed record PostgresJobTableStats(long TotalBytes, long EstimatedDeadTuples, long AutovacuumCount);

public sealed record PostgresWalStats(decimal BytesGenerated, DateTimeOffset? ResetAt);

public sealed record PostgresRecoveryState(bool InRecovery);

public sealed record PostgresReplicationStats(long ConnectedSenders, decimal? LargestReplayBacklogBytes);

public sealed record PostgresStoreDiagnostics(
    StoreSnapshotFact<PostgresSessionCount> Sessions,
    StoreSnapshotFact<PostgresLockWaitCount> LockWaits,
    StoreSnapshotFact<StoreByteCount> DatabaseSize,
    StoreSnapshotFact<PostgresJobTableStats> JobsTable,
    StoreSnapshotFact<PostgresWalStats> Wal,
    StoreSnapshotFact<PostgresRecoveryState> Recovery,
    StoreSnapshotFact<PostgresReplicationStats> Replication)
{
    /// <summary>The workflow tables' total size (<c>wf_*</c> with indexes and TOAST); unavailable where they do not exist.</summary>
    public StoreSnapshotFact<StoreByteCount> WorkflowTables { get; init; } = new(StoreSnapshotScope.Store, StoreSnapshotStatus.Unavailable, null);

    public DateTimeOffset? SampledAt { get; init; }
}

internal interface IPostgresStoreDiagnosticsSource
{
    Task<PostgresStoreDiagnostics> ObserveDiagnosticsAsync(CancellationToken ct);
}

public sealed record RedisMemoryStats(long? UsedBytes, long? LimitBytes, double? FragmentationRatio);

public sealed record RedisActivityStats(long? ConnectedClients, long? CommandsPerSecond, long? EvictedKeys);

[JsonConverter(typeof(JsonStringEnumConverter<RedisAofStatus>))]
public enum RedisAofStatus { Ok, Error }

public sealed record RedisAofStats(bool? Enabled, long? CurrentBytes, RedisAofStatus? LastWrite,
    bool? RewriteInProgress, bool? RewriteScheduled, RedisAofStatus? LastRewrite);

[JsonConverter(typeof(JsonStringEnumConverter<RedisNodeRole>))]
public enum RedisNodeRole { Primary, Replica }

public sealed record RedisReplicationStats(RedisNodeRole? Role, long? ConnectedReplicas, long? ReplicationOffset,
    long? ReplicaAppliedOffset, bool? PrimaryLinkUp);

public sealed record RedisIntentRecovery(bool Pending, int? NextProjectionIndex);

/// <summary>One change this process observed in its write authority (a verification, a closed lease, a blocked promotion).</summary>
public sealed record RedisAuthorityEvent(DateTimeOffset At, string Text);

/// <summary>One cluster node as the voting nodes report it (22 §2.6): <c>Role</c> is <c>primary</c> or <c>replica</c>, <c>Health</c> is <c>ok</c>,
/// <c>fail?</c>, <c>fail</c> or <c>unknown</c>, and <c>OwnsApplicationSlot</c> marks the node holding this application's slot.</summary>
public sealed record RedisClusterNodeObservation(string Address, string Role, string Health, int Slots, bool OwnsApplicationSlot, bool MovingApplicationSlot);

/// <summary>
/// Write authority as this process sees it (22 §2.5, §2.6): <c>State</c> is <c>verified</c>, <c>unresolved</c> (retries on its own) or
/// <c>blocked</c> (an operator must reconcile the histories and restart). <c>Mode</c> is <c>sentinel</c> or <c>cluster</c>; in Cluster mode
/// <c>Slot</c> is the application's hash slot, <c>Nodes</c> the nodes the voters report, and the <c>Sentinels…</c> counts are the voting nodes.
/// Observed by this process only; not a cluster-wide verdict.
/// </summary>
public sealed record RedisAuthorityObservation(string State, string? Reason, string? Primary, long Epoch, int SentinelsAgreeing, int SentinelsConfigured,
    DateTimeOffset? VerifiedAt, IReadOnlyList<RedisAuthorityEvent> Recent, string Mode = "sentinel", int? Slot = null,
    IReadOnlyList<RedisClusterNodeObservation>? Nodes = null);

public sealed record RedisStoreDiagnostics(
    StoreSnapshotFact<RedisMemoryStats> Memory,
    StoreSnapshotFact<RedisActivityStats> Activity,
    StoreSnapshotFact<RedisAofStats> Aof,
    StoreSnapshotFact<RedisReplicationStats> Replication)
{
    public StoreSnapshotFact<RedisIntentRecovery> IntentRecovery { get; init; } =
        new(StoreSnapshotScope.Application, StoreSnapshotStatus.Unavailable, null);

    /// <summary>Unsupported for a standalone primary.</summary>
    public StoreSnapshotFact<RedisAuthorityObservation> Authority { get; init; } =
        new(StoreSnapshotScope.Process, StoreSnapshotStatus.Unsupported, null);

    public DateTimeOffset? SampledAt { get; init; }
}

internal interface IRedisStoreDiagnosticsSource
{
    Guid? DiagnosticsStoreId { get; }

    Task<RedisStoreDiagnostics> ObserveDiagnosticsAsync(CancellationToken ct);
}

[JsonConverter(typeof(JsonStringEnumConverter<StoreProviderCapability>))]
public enum StoreProviderCapability
{
    BatchClaim,
    BatchFinish,
    BatchRenewal,
    RateAdmission,
    Scheduling,
    Retention,
    WakeNotifications,
    OutboxDestination,
}

/// <summary>Host-observed store state. Facts can be independently unavailable, stale or hidden.</summary>
public sealed record ManagementStoreSnapshot(
    string Application,
    string Provider,
    DateTimeOffset ObservedAt,
    DateTimeOffset? LastSuccessfulAt,
    double? LastSuccessfulAgeSeconds,
    StoreConnectionObservation Connection,
    IReadOnlyList<StoreRoleObservation> Roles,
    StoreSnapshotFact<StoreApplicationObservation> Admission,
    StoreSnapshotFact<StoreIdentityObservation> Identity,
    StoreSnapshotFact<StoreProfileObservation> Persistence,
    StoreSnapshotFact<IReadOnlyList<StoreProviderCapability>> Capabilities,
    StoreSnapshotFact<string> ServerVersion,
    StoreSnapshotFact<string> Recovery,
    StoreSnapshotFact<string> Topology)
{
    public SqliteStoreDiagnostics? Sqlite { get; init; }

    public PostgresStoreDiagnostics? Postgres { get; init; }

    public RedisStoreDiagnostics? Redis { get; init; }

    /// <summary>Recent changes observed by this management process, oldest first.</summary>
    public IReadOnlyList<StoreCheckObservation> RecentChecks { get; init; } = [];

    public StoreTrend? Trend { get; init; }

    public StoreSnapshotStatus TrendStatus { get; init; } = StoreSnapshotStatus.Unavailable;

    internal static ManagementStoreSnapshot Unobserved(DateTimeOffset now) => new("", "unknown", now, null, null,
        new(StoreSnapshotScope.Process, StoreReachability.Unknown, "not_observed"), [],
        new(StoreSnapshotScope.Application, StoreSnapshotStatus.Unavailable, null),
        new(StoreSnapshotScope.Store, StoreSnapshotStatus.Unavailable, null),
        new(StoreSnapshotScope.Process, StoreSnapshotStatus.Unavailable, null),
        new(StoreSnapshotScope.Process, StoreSnapshotStatus.Unavailable, null),
        new(StoreSnapshotScope.ProviderNode, StoreSnapshotStatus.Unavailable, null),
        new(StoreSnapshotScope.Store, StoreSnapshotStatus.Unavailable, null),
        new(StoreSnapshotScope.ProviderNode, StoreSnapshotStatus.Unavailable, null));
}
