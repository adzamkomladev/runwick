using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Dispatching;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.ReferenceModel;
using StackExchange.Redis;
using StackExchange.Redis.Configuration;

namespace Runwick.Redis.Tests;

/// <summary>One AOF-always server per test class (<c>runwick-redis-r01-*</c>), removed when the class ends.</summary>
public sealed class R01Server : IAsyncLifetime
{
    internal RedisNode Node { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Node = await RedisNode.StartAsync(namePrefix: "runwick-redis-r01-");
        // ~39 kill -9 restarts: with the default reconnect back-off (ConnectTimeout/2 = 2.5 s between attempts, checked once per 1 s
        // heartbeat) every client sat ~3 s per restart after Redis was already ready. Only the timing of the retries changes.
        // The store builds its own ConfigurationOptions from the connection string, so a provider is the one test-side hook.
        DefaultOptionsProvider.AddProvider(_prompt = new PromptReconnect(Node.Port));
        await RunwickRedisMigrations.MigrateAsync(Node.Configuration, TestContext.Current.CancellationToken);
    }

    PromptReconnect? _prompt;

    public async ValueTask DisposeAsync()
    {
        _prompt?.Retire(); // SE.Redis has no unregister: a later server on the same port must not inherit it
        await Node.DisposeAsync();
    }
}

/// <summary>
/// Reconnect attempts every 100 ms (heartbeat 200 ms) for connections to this class's server only, while it lives (its container
/// holds the port until then); every other default unchanged.
/// </summary>
sealed class PromptReconnect(int port) : DefaultOptionsProvider
{
    volatile bool _retired;

    public void Retire() => _retired = true;

    public override bool IsMatch(EndPoint endpoint) =>
        !_retired && (endpoint is IPEndPoint { Port: var p } && p == port || endpoint is DnsEndPoint { Port: var d } && d == port);

    public override IReconnectRetryPolicy ReconnectRetryPolicy => new LinearRetry(100);

    public override TimeSpan HeartbeatInterval => TimeSpan.FromMilliseconds(200);
}

/// <summary>Runs alone: each kill frees the server's port until the restart, and nothing else may bind it and inherit <see cref="PromptReconnect"/>.</summary>
[CollectionDefinition(nameof(RedisCrashTests), DisableParallelization = true)]
public sealed class RedisCrashCollection;

/// <summary>
/// REDIS-01 (22 §12) with kill -9: every write prefix of each operation is interrupted, the server is killed and restarted from the
/// AOF, reads must answer Recovering, and the resend must give the state and reply of a clean run byte for byte. The clean run is the
/// same stored decision (an intent fixes the decision time and every ID) projected with no interruption on a copy of the state the
/// command started from, under a second application prefix of the same server.
/// </summary>
[Collection(nameof(RedisCrashTests))]
[Trait("Category", "Contract")]
[Trait("Item", "SP-025")]
public sealed class RedisCrashTests(R01Server server) : IClassFixture<R01Server>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly ControlActor Actor = new("user:r01", null, "host", "test");

    RedisNode Node => server.Node;

    /// <summary>One operation: builds fresh state and returns the call to interrupt and resend.</summary>
    /// <summary>
    /// <paramref name="Envelope"/>: the batch has no receipt of its own (FinishMany, PF-06), so a resend is a new batch call whose
    /// envelope time is its own; each item replays its stored receipt, and the items are what is compared.
    /// </summary>
    sealed record Operation(bool Receipt, Func<TestClient, RedisCrashTests, Task<Func<Task<object?>>>> Prepare, bool Envelope = false);

    static readonly Dictionary<string, Operation> Operations = new()
    {
        ["Finish"] = new(true, async (c, t) =>
        {
            var lease = await t.ReserveBegin(c, new PingJob("f" + Guid.NewGuid().ToString("N")[..6]));
            var (id, na) = Identity();
            return async () => await c.FinishAsync(lease, AttemptOutcome.Succeeded, commandId: id, notAfter: na);
        }),
        // Reserve under a concurrency scope: the permit and the scope fence are written with the lease.
        ["Reserve+permit+fence"] = new(true, async (c, _) =>
        {
            await c.Dispatcher.DispatchAsync(new ResourceJob("rv" + Guid.NewGuid().ToString("N")[..6], "res" + Guid.NewGuid().ToString("N")[..6]), cancellationToken: Ct);
            var (id, na) = Identity();
            return async () => await c.ReserveAsync(commandId: id, notAfter: na);
        }),
        // Begin of a job with two rate scopes: the rate grants are written with it.
        ["Begin+rate-grants"] = new(true, async (c, _) =>
        {
            var s = Guid.NewGuid().ToString("N")[..6];
            await c.Dispatcher.DispatchAsync(new RatedOrderJob("bg" + s, "fa" + s, "fb" + s), cancellationToken: Ct);
            var lease = (await c.ReserveAsync()).Value!.Lease.Handle;
            var (id, na) = Identity();
            return async () => await c.BeginAsync(lease, id, na);
        }),
        ["Release"] = new(true, async (c, _) =>
        {
            await c.Dispatcher.DispatchAsync(new PingJob("rl" + Guid.NewGuid().ToString("N")[..6]), cancellationToken: Ct);
            var lease = (await c.ReserveAsync()).Value!.Lease.Handle;
            var (id, na) = Identity();
            return async () => await c.ReleaseAsync(lease, id, na);
        }),
        ["ReserveAndBegin"] = new(true, async (c, _) =>
        {
            await c.Dispatcher.DispatchManyAsync([new BatchDispatchItem(new PingJob("rb1" + Guid.NewGuid())), new BatchDispatchItem(new PingJob("rb2" + Guid.NewGuid()))],
                cancellationToken: Ct);
            var (id, na) = Identity();
            return async () => await c.ReserveAndBeginAsync(2, commandId: id, notAfter: na);
        }),
        ["FinishMany"] = new(true, async (c, _) =>
        {
            await c.Dispatcher.DispatchManyAsync([new BatchDispatchItem(new PingJob("fm1" + Guid.NewGuid())), new BatchDispatchItem(new PingJob("fm2" + Guid.NewGuid()))],
                cancellationToken: Ct);
            var claimed = (await c.ReserveAndBeginAsync(2)).Value!.Outcomes.Select(o => o.Reserved!.Lease.Handle).ToList();
            var items = claimed.Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded)).ToList();
            var id = Guid.CreateVersion7();
            return async () => await c.FinishManyAsync(items, id);
        }, Envelope: true),
        ["Recover"] = new(true, async (c, _) =>
        {
            await c.Dispatcher.DispatchAsync(new PingJob("rc" + Guid.NewGuid().ToString("N")[..6]), cancellationToken: Ct);
            var lease = (await c.ReserveAsync(lease: TimeSpan.FromSeconds(1))).Value!.Lease.Handle;
            await c.BeginAsync(lease);
            await Task.Delay(1300, Ct);
            var expired = (await c.Driver.ListExpiredLeasesAsync(c.Application, 10, Ct)).Single(e => e.JobId == lease.JobId);
            var (id, na) = Identity();
            return async () => await c.RecoverAsync(expired, id, na);
        }),
        // A Dispatch binding a uniqueness window key.
        ["Dispatch+window"] = new(true, (c, _) =>
        {
            var s = Guid.NewGuid().ToString("N")[..6];
            var p = c.Prepared.Prepare(new PingJob("wd" + s), new DispatchOptions { Uniqueness = new DispatchUniqueness(null, "wk" + s, TimeSpan.FromHours(1)) });
            return Task.FromResult<Func<Task<object?>>>(async () => await c.Prepared.DispatchAsync(p, Ct));
        }),
        // 60 jobs: more than 100 after-images, so prefixes also fall between projection batches.
        ["DispatchMany60"] = new(true, (c, _) =>
        {
            var s = Guid.NewGuid().ToString("N")[..6];
            var p = c.Prepared.PrepareMany([.. Enumerable.Range(0, 60).Select(i => new BatchDispatchItem(new PingJob($"big{s}-{i}")))]);
            return Task.FromResult<Func<Task<object?>>>(async () => await c.Prepared.DispatchAsync(p, Ct));
        }),
        ["Cancel"] = new(true, async (c, _) =>
        {
            var s = Guid.NewGuid().ToString("N")[..6];
            var job = (await c.Dispatcher.DispatchAsync(new KeyedJob("c" + s, "k" + s), cancellationToken: Ct)).JobId.Value;
            var detail = (await c.Services.GetRequiredService<IManagementQueryStore>().GetJobAsync(c.Application, job, Ct)).Value!.Job;
            var cmd = c.Command(new CancelRequest(job, detail.Generation, detail.Revision, Actor));
            return async () => await c.Services.GetRequiredService<IJobControlStore>().CancelAsync(cmd, Ct);
        }),
        ["ReceiveOutbox"] = new(true, (c, _) =>
        {
            var prepared = c.Services.GetRequiredService<DispatchPreparer>().Prepare(c.Runtime.StoreId, new PingJob("o" + Guid.NewGuid()), null);
            var identity = new OutboxSourceIdentity(Guid.NewGuid(), Guid.CreateVersion7());
            var cut = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds());
            var fingerprint = OutboxFingerprints.Delivery(prepared.StoreId, prepared.Application, identity, cut.ToUnixTimeMilliseconds(), prepared.Intent, prepared.Digests);
            var command = new StoreCommand<ReceiveOutboxRequest>(c.Application, Guid.CreateVersion7(),
                DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds()),
                new ReceiveOutboxRequest(identity, new DispatchItem(prepared.Intent, prepared.Scopes, prepared.Digests), cut, fingerprint, prepared.StoreId));
            return Task.FromResult<Func<Task<object?>>>(async () => await ((IOutboxDestinationStore)c.Driver).ReceiveOutboxAsync(command, Ct));
        }),
        // No receipt (03 §8.1): there is no resend, the next writer publishes the stored decision.
        ["PublishPresence"] = new(false, (c, t) =>
        {
            var seq = ++t._presenceSeq;
            var record = new PresenceRecord(c.WorkerInstanceId, seq, 1, "ready", Environment.ProcessId, "host", "build", ["default"],
                new Dictionary<string, int>(), c.Contracts, TimeSpan.FromMinutes(5));
            return Task.FromResult<Func<Task<object?>>>(async () => await c.Driver.PublishPresenceAsync(c.Application, record, Ct));
        }),
        ["RenewMany"] = new(false, async (c, t) =>
        {
            var leases = new List<LeaseHandle>();
            for (var i = 0; i < 3; i++)
            {
                await c.Dispatcher.DispatchAsync(new PingJob("rn" + Guid.NewGuid()), cancellationToken: Ct);
                leases.Add((await c.ReserveAsync()).Value!.Lease.Handle);
            }

            return async () => await c.RenewManyAsync(leases, TimeSpan.FromMinutes(5));
        }),
        // Receipt cleanup: three ownership receipts are aged past their retention, then one cleanup batch deletes them.
        ["Cleanup receipts"] = new(false, async (c, t) =>
        {
            for (var i = 0; i < 3; i++)
            {
                await c.Dispatcher.DispatchAsync(new PingJob("cl" + Guid.NewGuid()), cancellationToken: Ct);
                await c.ReserveAsync();
            }

            var db = await t.DbAsync();
            var index = RxClient.KeyPrefix(c.Application) + "rcpt:exp:ownership";
            foreach (var m in await db.SortedSetRangeByRankAsync(index))
            {
                await db.SortedSetAddAsync(index, m, 1);
            }

            var store = Store(c);
            return async () => await store.Runner.WriteAsync(
                new RxOp(c.Application, Guid.CreateVersion7(), Runwick.Protocol.Operations.CleanupBatch, DateTimeOffset.UtcNow.AddSeconds(30), null, RxLane.Background, 'n'),
                RxScript.Write("cleanup"), [RecordClasses.ReceiptsOwnership, "batch", 100, 1 << 20, "", RedisStore.RetDefaultHours], Ct);
        }),
    };

    /// <summary>All operations; <c>RUNWICK_R01_ONLY=a,b</c> narrows a rerun to some of them (the full class is the evidence).</summary>
    public static TheoryData<string> Names =>
    [
        .. Operations.Keys.Where(k => Environment.GetEnvironmentVariable("RUNWICK_R01_ONLY") is not { Length: > 0 } only || only.Split(',').Contains(k)),
    ];

    long _presenceSeq;
    ConnectionMultiplexer? _admin;

    static (Guid Id, DateTimeOffset NotAfter) Identity() => (Guid.CreateVersion7(), DateTimeOffset.UtcNow.AddSeconds(60));

    static RedisStore Store(TestClient c) => c.Services.GetRequiredService<RedisStore>();

    async Task<IDatabase> DbAsync()
    {
        _admin ??= await ConnectionMultiplexer.ConnectAsync(Node.Configuration + ",allowAdmin=true,abortConnect=false,connectTimeout=5000");
        return _admin.GetDatabase();
    }

    async Task<LeaseHandle> ReserveBegin(TestClient c, IQueueJob job)
    {
        await c.Dispatcher.DispatchAsync(job, cancellationToken: Ct);
        var lease = (await c.ReserveAsync()).Value!.Lease.Handle;
        Assert.Equal(StoreStatus.Applied, (await c.BeginAsync(lease)).Reply.Status);
        return lease;
    }

    /// <summary>Retries while the client reconnects after the crash (calls fail fast meanwhile, nothing is queued).</summary>
    /// <summary>Resends only while the client is still reconnecting after a restart: the command was never sent (store_unavailable).</summary>
    static async Task<T> NotYetSent<T>(Func<Task<T>> call)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (DateTime.UtcNow < until && ex is StoreNotAppliedException or StoreUnavailableException)
            {
                await Task.Delay(200, Ct);
            }
        }
    }

    static async Task<T> Retry<T>(Func<Task<T>> call)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (DateTime.UtcNow < until && ex is StoreNotAppliedException or StoreUnavailableException or RedisException
                or TimeoutException or StoreOutcomeUnknownException { Code: "commit_outcome_unknown" })
            {
                await Task.Delay(200, Ct);
            }
        }
    }

    /// <summary>The write counts to interrupt after: every one up to 30, then every 25th and each projection-batch boundary.</summary>
    static IEnumerable<int> Prefixes()
    {
        for (var n = 1; n <= 1200; n++)
        {
            if (n <= 30 || n % 25 == 0 || (n % 100) is >= 98 or <= 3)
            {
                yield return n;
            }
        }
    }

    async Task<List<(string Key, byte[] Dump)>> DumpAsync(string app)
    {
        var db = await DbAsync();
        var keys = await KeysAsync(app);
        // Pipelined (one await for all keys): DispatchMany60 reaches ~9k keys, and one round trip per key made the case take ~17 min.
        var dumps = await Task.WhenAll(keys.Select(k => db.KeyDumpAsync(k)));
        return [.. keys.Select((k, i) => (k[RxClient.KeyPrefix(app).Length..], dumps[i]!))];
    }

    async Task<List<string>> KeysAsync(string app)
    {
        var mux = _admin!;
        var srv = mux.GetServer(mux.GetEndPoints()[0]);
        var keys = new List<string>();
        await foreach (var k in srv.KeysAsync(pattern: RxClient.KeyPrefix(app) + "*", pageSize: 1000))
        {
            keys.Add(k!);
        }

        return keys;
    }

    /// <summary>
    /// Every key of the application as sorted lines <c>key|field|value</c> (values hex, so the comparison is on bytes). The receipt's
    /// <c>confirmed</c> marker of <paramref name="command"/> is left out: 22 §4.5 makes it a fresh write by each resend, holding its time.
    /// </summary>
    async Task<List<string>> StateAsync(string app, string? command)
    {
        var db = await DbAsync();
        var prefix = RxClient.KeyPrefix(app);
        // Every key is read concurrently so the commands pipeline; the lines are sorted below, so the order they arrive in is irrelevant.
        var perKey = await Task.WhenAll((await KeysAsync(app)).Select(async key =>
        {
            var lines = new List<string>();
            var k = key[prefix.Length..];
            static string H(RedisValue v) => Convert.ToHexString((byte[])v!);
            switch (await db.KeyTypeAsync(key))
            {
                case RedisType.Hash:
                    foreach (var e in await db.HashGetAllAsync(key))
                    {
                        // The confirmation time is the resend's own: "confirmed" in a per-item receipt, c:<item> in a call's finish receipts (22 §3.2).
                        var confirmation = e.Name == "confirmed" || (k.EndsWith(":f", StringComparison.Ordinal) && ((string)e.Name!).StartsWith("c:", StringComparison.Ordinal));
                        if (!(confirmation && (k == "rcpt:" + command || k == "rcpt:" + command + ":f" || (command == "*" && k.StartsWith("rcpt:", StringComparison.Ordinal)))))
                        {
                            lines.Add($"{k}|{H(e.Name)}|{H(e.Value)}");
                        }
                    }

                    break;
                case RedisType.SortedSet:
                    foreach (var e in await db.SortedSetRangeByRankWithScoresAsync(key))
                    {
                        lines.Add($"{k}|{H(e.Element)}|{e.Score:R}");
                    }

                    break;
                case RedisType.String:
                    lines.Add($"{k}||{H(await db.StringGetAsync(key))}");
                    break;
                case var other:
                    lines.Add($"{k}|type {other}");
                    break;
            }

            return lines;
        }));
        var all = perKey.SelectMany(l => l).ToList();
        all.Sort(StringComparer.Ordinal);
        return all;
    }

    static string FirstDifference(List<string> a, List<string> b)
    {
        var onlyA = a.Except(b).Take(3);
        var onlyB = b.Except(a).Take(3);
        return $"recovered only: [{string.Join("; ", onlyA)}] clean only: [{string.Join("; ", onlyB)}]";
    }

    static async Task<string> RawRead(TestClient c)
    {
        var store = Store(c);
        var a = await store.Runner.Client.EvalAsync(RxLane.Background, RxScript.Read("describe"), RxClient.Meta(c.Application),
            RxClient.ReadFrame(store.Runner.StoreId), null, Ct);
        return (string)a[0]!;
    }

    static byte[] B(RedisResult r) => r.IsNull ? [] : (byte[])r!;

    [Theory]
    [MemberData(nameof(Names))]
    [Trait("Case", "REDIS-01")]
    public async Task Kill_9_in_every_interrupted_state_restarts_from_the_AOF_hides_the_partial_state_and_resends_to_the_clean_runs_bytes(string name)
    {
        var op = Operations[name];
        await using var c = await TestClient.CreateAsync(RedisServer.Prefix + Node.Configuration, "r01_" + Guid.NewGuid().ToString("N")[..8],
            new HarnessFaultInjector(), r =>
            {
                TestJobs.Register(r);
                RateJobs.Register(r);
            });
        var store = Store(c);
        var db = await DbAsync();
        var meta = RxClient.Meta(c.Application);
        await db.HashSetAsync(meta, "caps", "{\"rate_admission\":1}");
        var trace = new List<(RxScript Script, RedisValue[] Args, RedisResult[] Reply)>();
        store.Runner.Client.Traced = (s, a, r) =>
        {
            lock (trace)
            {
                trace.Add((s, a, r));
            }
        };

        int pending = 0, compared = 0, last = 0;
        foreach (var n in Prefixes())
        {
            last = n;
            var call = await op.Prepare(c, this);
            var before = await DumpAsync(c.Application);
            store.Runner.Client.FailAfter = n;
            var thrown = false;
            try
            {
                await NotYetSent(call); // FailAfter rides in the script's arguments, so a call the reconnecting client never sent is resent as is
            }
            catch (Exception ex) when (ex is StoreOutcomeUnknownException or DispatchOutcomeUnknownException)
            {
                thrown = true;
            }
            finally
            {
                store.Runner.Client.FailAfter = 0;
            }

            if (!thrown)
            {
                break; // n is past the last write: every earlier prefix was interrupted
            }

            var held = await db.HashGetAsync(meta, ["guard", "intent", "intentsha"]);
            var guard = (string?)held[0] ?? "";
            await Node.CrashAndRestartAsync();
            await Retry(() => db.PingAsync());
            var firstRead = await Retry(() => RawRead(c)); // also waits until the client has reconnected
            if (guard.Length == 0)
            {
                // Published, only the reply was lost: the resend replays and changes nothing but the confirmation marker.
                if (op.Receipt)
                {
                    var published = await Retry(() => StateAsync(c.Application, "*"));
                    await Retry(call);
                    Assert.Equal(published, await StateAsync(c.Application, "*"));
                }

                continue;
            }

            pending++;
            Assert.Equal("RECOVERING", firstRead); // reads hide the partial state after the restart too

            RedisResult[]? recoveredReply = null;
            RedisValue[]? resendArgs = null;
            RxScript? script = null;
            if (op.Receipt)
            {
                lock (trace)
                {
                    trace.Clear();
                }

                await Retry(call);
                lock (trace)
                {
                    (script, resendArgs, recoveredReply) = trace.Last(e => (string)e.Reply[0]! == "R" && (string?)e.Args[3] == guard);
                }
            }
            else
            {
                Assert.True(await Retry(() => store.Runner.RecoverAsync(c.Application, "", RxLane.Background, Ct)));
            }

            Assert.Equal("", (string?)await db.HashGetAsync(meta, "guard") ?? "");
            var markers = op.Envelope ? "*" : guard; // a batch's items each write their own receipt's marker
            var recovered = await StateAsync(c.Application, markers);

            // The clean run: the start state under a second prefix, the same intent stored (write 1 exactly), projected uninterrupted.
            var reference = "r01ref_" + Guid.NewGuid().ToString("N")[..8];
            var refMeta = RxClient.Meta(reference);
            await Task.WhenAll(before.Select(e => db.KeyRestoreAsync(RxClient.KeyPrefix(reference) + e.Key, e.Dump)));

            await db.HashSetAsync(refMeta, [new("guard", held[0]), new("intent", held[1]), new("intentsha", held[2]), new("ipos", "1")]);
            var cleanReply = (RedisResult[])(await db.ScriptEvaluateAsync("return cmsgpack.unpack(redis.call('HGET', KEYS[1], 'intent')).reply", [refMeta]))!;
            for (var i = 0; i < 64; i++)
            {
                var r = await store.Runner.Client.EvalAsync(RxLane.Background, RxScript.Write("recovery"), refMeta, [0, "", 100], null, Ct);
                if ((string)r[0]! != "MORE")
                {
                    Assert.Equal("PUBLISHED", (string)r[0]!);
                    break;
                }
            }

            if (op.Receipt)
            {
                var replay = await store.Runner.Client.EvalAsync(RxLane.Background, script!, refMeta, resendArgs!, null, Ct);
                var got = recoveredReply!;
                // Field 6 is the decision time; for a receiptless batch envelope it is the resend's own call time.
                bool Compared(int i) => !(op.Envelope && i == 6);
                Assert.Equal(replay.Select(B).Where((_, i) => Compared(i)), got.Select(B).Where((_, i) => Compared(i)));
                // Against the reply the uninterrupted call returns: every field equal, except that a resend is marked replayed (03 §8.2);
                // in a batch envelope the items carry that mark.
                static byte[] Unmarked(byte[] json) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(json).Replace("\"replayed\":true", "\"replayed\":false", StringComparison.Ordinal));
                for (var i = 0; i < cleanReply.Length; i++)
                {
                    if (i != 3 && Compared(i))
                    {
                        var actual = op.Envelope && i == 7 ? Unmarked(B(got[i])) : B(got[i]);
                        Assert.True(B(cleanReply[i]).AsSpan().SequenceEqual(actual), $"{name} n={n}: reply field {i} differs");
                    }
                }

                Assert.Equal(op.Envelope ? "0" : "1", (string?)got[3]);
            }

            var clean = await StateAsync(reference, markers);
            Assert.True(clean.SequenceEqual(recovered), $"{name} n={n}: {FirstDifference(recovered, clean)}");
            compared++;
            await Task.WhenAll((await KeysAsync(reference)).Chunk(500).Select(ks => db.KeyDeleteAsync([.. ks.Select(k => (RedisKey)k)])));
        }

        store.Runner.Client.Traced = null;
        TestContext.Current.SendDiagnosticMessage($"REDIS-01 kill -9 {name}: completed after {last} writes; {pending} pending states killed, {compared} compared with the clean run");
        Assert.True(pending >= 2, $"{name}: only {pending} pending states");
        Assert.Equal(pending, compared);
        Assert.Empty(SnapshotInvariants.Violations((await RedisSnapshotReader.ReadAsync(_admin!, c.Application)).Model));
    }
}
