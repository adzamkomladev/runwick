using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Redis.Store;
using StackExchange.Redis;

namespace Runwick.Redis.Tests;

/// <summary>
/// The lean add path (22 §4.1): Dispatch/1 and DispatchMany/1 of plain items are decided by lean/dispatch.lua, every other shape by the
/// generic frame. Each case runs the same commands (same ARGV) through the bundled script and through the same script forced to its
/// generic frame, on two copies of one application's keyspace, and compares every key (type and value), every reply, the replay of each
/// command and the wake hints, with each call's decision time folded to a token. The bundled script counts its GENERIC() calls, so each
/// case also says which path decided it.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "PF2-F")]
[Collection(nameof(RedisServerState))]
public sealed partial class RedisLeanDispatchTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    const string LeanMarker = "\nend\n-- Lean worker paths";

    [GeneratedRegex(@"INJECTED [a-z ]+ after write \d+")]
    private static partial Regex Injected();

    /// <summary>One copy of the source keyspace and the script that runs on it.</summary>
    sealed class Side(IDatabase db, IServer server, string prefix, string script, ISubscriber sub)
    {
        public string Prefix { get; } = prefix;

        public RedisKey Meta => Prefix + "meta";

        public List<string> Times { get; } = [];

        public ConcurrentQueue<string> Wakes { get; } = new();

        public async Task SubscribeAsync() =>
            await sub.SubscribeAsync(RedisChannel.Literal(Prefix + "wake"), (_, m) => Wakes.Enqueue((string)m!));

        public async Task UnsubscribeAsync() => await sub.UnsubscribeAsync(RedisChannel.Literal(Prefix + "wake"));

        public async Task ResetAsync(string from)
        {
            await foreach (var k in server.KeysAsync(pattern: Prefix + "*"))
            {
                await db.KeyDeleteAsync(k);
            }

            await foreach (var k in server.KeysAsync(pattern: from + "*"))
            {
                await db.KeyRestoreAsync(Prefix + ((string)k!)[from.Length..], (await db.KeyDumpAsync(k))!);
            }

            Times.Clear();
            Wakes.Clear();
        }

        async Task<string[]> EvalAsync(string text, RedisValue[] args)
        {
            await Task.Delay(3, Ct); // no two calls in one millisecond: each decision time is its own token
            try
            {
                return [.. ((RedisResult[])(await db.ScriptEvaluateAsync(text, [Meta], args))!).Select(x => (string?)x ?? "")];
            }
            catch (RedisServerException ex)
            {
                return ["ERR", Injected().Match(ex.Message) is { Success: true } m ? m.Value : ex.Message];
            }
        }

        /// <summary>The command, then (as the client would) the publication of a pending or interrupted intent and a resend.</summary>
        public async Task<List<string[]>> RunAsync(RedisValue[] args, string command, Func<Task>? afterFirst = null)
        {
            var replies = new List<string[]> { await EvalAsync(script, args) };
            if (afterFirst is not null)
            {
                await afterFirst();
            }

            var first = replies[0][0];
            if (first is "P" or "ERR")
            {
                for (var i = 0; i < 64; i++)
                {
                    var r = await EvalAsync(RxScript.Write("recovery").Text, [0, first == "P" ? command : "", 100]);
                    replies.Add(r);
                    if (r[0] != "MORE")
                    {
                        break;
                    }
                }

                var resend = (RedisValue[])args.Clone();
                resend[0] = 0;
                replies.Add(await EvalAsync(script, resend));
            }

            foreach (var r in replies)
            {
                if (r[0] == "R" && r[6] != "")
                {
                    Times.Add(r[6]);
                }
                else if (r[0] == "PUBLISHED")
                {
                    Times.Add(r[8]);
                }
            }

            return replies;
        }

        /// <summary>Every key of the copy, by name without the prefix: type and value (hash fields and set members sorted), raw bytes as Latin-1.</summary>
        public async Task<List<string>> DumpAsync(params string[] maskedMeta)
        {
            var lines = new List<string>();
            await foreach (var k in server.KeysAsync(pattern: Prefix + "*"))
            {
                var name = ((string)k!)[Prefix.Length..];
                if (name == "generic")
                {
                    continue;
                }

                static string B(RedisValue v) => Encoding.Latin1.GetString((byte[])v!);
                switch (await db.KeyTypeAsync(k))
                {
                    case RedisType.Hash:
                        foreach (var e in (await db.HashGetAllAsync(k)).OrderBy(e => B(e.Name), StringComparer.Ordinal))
                        {
                            var masked = (name == "meta" && maskedMeta.Contains((string)e.Name!)) || (string?)e.Name == "confirmed";
                            lines.Add("H " + name + " " + B(e.Name) + " = " + (masked ? "*" : B(e.Value)));
                        }

                        break;
                    case RedisType.SortedSet:
                        foreach (var e in (await db.SortedSetRangeByRankWithScoresAsync(k)).OrderBy(e => B(e.Element), StringComparer.Ordinal))
                        {
                            lines.Add("Z " + name + " " + B(e.Element) + " @ " + e.Score.ToString(CultureInfo.InvariantCulture));
                        }

                        break;
                    case RedisType.String:
                        lines.Add("S " + name + " = " + B(await db.StringGetAsync(k)));
                        break;
                    case var t:
                        lines.Add("? " + name + " " + t);
                        break;
                }
            }

            lines.Sort(StringComparer.Ordinal);
            return lines;
        }

        /// <summary>The text with each decision time of this copy (and the window expiry 60 s after it) replaced by its token.</summary>
        public string Fold(string text)
        {
            var seen = new List<string>();
            foreach (var t in Times.Where(t => !seen.Contains(t)))
            {
                seen.Add(t);
                var token = "T" + seen.Count.ToString(CultureInfo.InvariantCulture);
                text = text.Replace(t, token, StringComparison.Ordinal)
                    .Replace((long.Parse(t, CultureInfo.InvariantCulture) + 60000).ToString(CultureInfo.InvariantCulture), token + "+w", StringComparison.Ordinal);
            }

            return text;
        }

        public async Task<long> GenericCallsAsync() => (long)await db.HashGetAsync(Prefix + "generic", Operations.Dispatch)
            + (long)await db.HashGetAsync(Prefix + "generic", Operations.DispatchMany) + (long)await db.HashGetAsync(Prefix + "generic", Operations.ManagementDispatch);
    }

    sealed class Bench
    {
        public required DriverFixture F { get; init; }
        public required RedisStore Store { get; init; }
        public required string Source { get; init; }
        public required Side Lean { get; init; }
        public required Side Generic { get; init; }
    }

    static async Task<Bench> OpenAsync(string name)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        await c.Dispatcher.DispatchAsync(new PingJob("seed"), cancellationToken: Ct); // a stored job and event before every case
        var mux = await RedisServer.AdminAsync();
        var db = mux.GetDatabase();
        var server = mux.GetServer(mux.GetEndPoints()[0]);
        var source = RxClient.KeyPrefix(f.Application);
        foreach (var q in new[] { "qa", "qb", "qc" })
        {
            await db.HashSetAsync(source + "queues", q, "{}");
        }

        var bundled = RxScript.Write("dispatch").Text;
        Assert.Contains("local function GENERIC()\n", bundled, StringComparison.Ordinal);
        Assert.Contains(LeanMarker, bundled, StringComparison.Ordinal);
        var counting = bundled.Replace("local function GENERIC()\n",
            "local function GENERIC()\nredis.call('HINCRBY', string.sub(KEYS[1], 1, #KEYS[1] - 4) .. 'generic', ARGV[3], 1)\n", StringComparison.Ordinal);
        var generic = bundled.Replace(LeanMarker, "\nend\ndo return GENERIC() end\n-- Lean worker paths", StringComparison.Ordinal);
        var sub = mux.GetSubscriber();
        var b = new Bench
        {
            F = f, Store = c.Services.GetRequiredService<RedisStore>(), Source = source,
            Lean = new Side(db, server, RxClient.KeyPrefix(f.Application + "-lean"), counting, sub),
            Generic = new Side(db, server, RxClient.KeyPrefix(f.Application + "-generic"), generic, sub),
        };
        await b.Lean.SubscribeAsync();
        await b.Generic.SubscribeAsync();
        return b;
    }

    static async Task CloseAsync(Bench b)
    {
        await b.Lean.UnsubscribeAsync();
        await b.Generic.UnsubscribeAsync();
        await b.Lean.ResetAsync("rw:{none}:");
        await b.Generic.ResetAsync("rw:{none}:");
        await b.F.DisposeAsync();
    }

    static string NewId() => Guid.CreateVersion7().ToString("N");

    static readonly long Later = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();

    /// <summary>An item's script arguments before its payload (RedisStore.AddItemArgs's 15 values).</summary>
    static string[] Item(string jobId, string queue = "qa", string priority = "medium", long? notBefore = null, string? akey = null,
        string? wkey = null, bool scope = false, bool rate = false, long? timeout = 30000, string name = "test.ping") =>
        [
            jobId, name, "1", "json", "2", queue, priority, notBefore?.ToString(CultureInfo.InvariantCulture) ?? "",
            """{"business":{"k":"v \" é"},"diagnostic":{}}""", "3", "2", timeout?.ToString(CultureInfo.InvariantCulture) ?? "",
            """{"backoff":"exponential","evaluatorVersion":1,"initialDelay":1000,"jitterKind":"full","maximumDelay":60000}""",
            """{"backoff":"exponential","evaluatorVersion":1,"initialDelay":500,"jitterKind":"full","maximumDelay":5000}""",
            akey is null && wkey is null && !scope && !rate ? "" : new JsonObject
            {
                ["akey"] = akey, ["wkey"] = wkey, ["wms"] = wkey is null ? null : (int?)60000, ["biz"] = new string('a', 64), ["pol"] = new string('b', 64),
                ["scopes"] = scope ? new JsonArray(new JsonObject { ["kind"] = "resource", ["key"] = "r1", ["capacity"] = 1, ["id"] = NewId() }) : new JsonArray(),
                ["rates"] = rate ? new JsonArray(new JsonObject { ["kind"] = "api", ["key"] = "k", ["limit"] = 10, ["window"] = 1000, ["id"] = NewId() }) : new JsonArray(),
            }.ToJsonString(),
        ];

    static byte[] Payload(string id) => [.. Encoding.UTF8.GetBytes("{\"id\":\"" + id + "\",\"text\":\"é\"}"), 0x00, 0xff];

    /// <summary>A command's full ARGV (frame and operation arguments) and its command id as hex.</summary>
    sealed record Call(RedisValue[] Args, string Command, bool Lean);

    static Call Command(Bench b, string op, IReadOnlyList<string[]> items, bool lean, string actor = "", long? notAfter = null, bool receipt = true,
        Guid? commandId = null, bool many = true)
    {
        var id = commandId ?? Guid.CreateVersion7();
        var na = notAfter ?? DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds();
        var rxop = new RxOp(b.F.Application, id, op, DateTimeOffset.FromUnixTimeMilliseconds(na), receipt ? SHA256.HashData(id.ToByteArray()) : null,
            RxLane.Producer, 'c');
        var args = new List<RedisValue> { "0", many && op == Operations.DispatchMany ? "1" : "0", "initial", actor, items.Count };
        foreach (var item in items)
        {
            args.AddRange(item.Select(v => (RedisValue)v));
            args.Add(Payload(item[0]));
        }

        var frame = b.Store.Runner.Client.Frame(rxop, b.Store.StoreId, [.. args]);
        frame[0] = 0;
        return new Call(frame, RxClient.Hex(id), lean);
    }

    static Call Single(Bench b, string[] item, bool lean = true, long? notAfter = null, bool receipt = true) =>
        Command(b, Operations.Dispatch, [item], lean, notAfter: notAfter, receipt: receipt);

    static Call Many(Bench b, IReadOnlyList<string[]> items, bool lean = true) => Command(b, Operations.DispatchMany, items, lean);

    /// <summary>Runs the calls in order on fresh copies of the source; after each, the replies, every key and the wake hints must match.</summary>
    static async Task CaseAsync(Bench b, string name, params Call[] calls)
    {
        await b.Lean.ResetAsync(b.Source);
        await b.Generic.ResetAsync(b.Source);
        foreach (var (call, i) in calls.Select((c, i) => (c, i)))
        {
            var before = await b.Lean.GenericCallsAsync();
            var lean = await b.Lean.RunAsync(call.Args, call.Command);
            var generic = await b.Generic.RunAsync(call.Args, call.Command);
            var where = name + " call " + i;
            Assert.True(call.Lean == (await b.Lean.GenericCallsAsync() == before), where + (call.Lean ? " was not decided by the lean path" : " did not go to GENERIC()"));
            Assert.Equal(generic.Select(r => b.Generic.Fold(string.Join(" | ", r))), lean.Select(r => b.Lean.Fold(string.Join(" | ", r))));
            Assert.Equal((await b.Generic.DumpAsync()).Select(b.Generic.Fold), (await b.Lean.DumpAsync()).Select(b.Lean.Fold));
        }

        // Each command again: the replay (or the same refusal) from both copies.
        foreach (var call in calls)
        {
            var lean = await b.Lean.RunAsync(call.Args, call.Command);
            var generic = await b.Generic.RunAsync(call.Args, call.Command);
            Assert.Equal(generic.Select(r => b.Generic.Fold(string.Join(" | ", r))), lean.Select(r => b.Lean.Fold(string.Join(" | ", r))));
        }

        Assert.Equal((await b.Generic.DumpAsync()).Select(b.Generic.Fold), (await b.Lean.DumpAsync()).Select(b.Lean.Fold));
        await Task.Delay(200, Ct);
        // As a multiset: the client library runs subscription handlers concurrently, so arrival order says nothing.
        Assert.Equal(b.Generic.Wakes.Order(StringComparer.Ordinal), b.Lean.Wakes.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Case", "LS-04")]
    public async Task Plain_adds_take_the_lean_path_and_leave_the_generic_keyspace_and_replies()
    {
        var b = await OpenAsync("ls04");
        try
        {
            await CaseAsync(b, "one job", Single(b, Item(NewId())));
            await CaseAsync(b, "one job without a timeout or a receipt", Single(b, Item(NewId(), timeout: null), receipt: false));
            string[] queues = ["qa", "qb", "qc"], priorities = ["high", "medium"];
            await CaseAsync(b, "100 jobs, three queues, two priorities",
                Many(b, [.. Enumerable.Range(0, 100).Select(i => Item(NewId(), queues[i % 3], priorities[i % 2], name: i % 4 == 0 ? "test.other" : "test.ping"))]));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await CaseAsync(b, "delayed jobs",
                Many(b, [Item(NewId(), "qa", notBefore: Later), Item(NewId(), "qb", notBefore: Later + 5), Item(NewId(), "qb", notBefore: now - 1000)]),
                Many(b, [Item(NewId(), "qa", notBefore: Later - 10), Item(NewId(), "qa", notBefore: Later + 10)]));
            await CaseAsync(b, "two calls on one queue and job name", Many(b, [Item(NewId()), Item(NewId())]), Single(b, Item(NewId())));
            await CaseAsync(b, "ids in descending order", Many(b, [Item("ff" + NewId()[2..]), Item("0a" + NewId()[2..]), Item("7" + NewId()[1..])]));

            // The generic frame decides every other shape.
            await CaseAsync(b, "unregistered queue", Many(b, [Item(NewId()), Item(NewId(), "nope")], lean: false));
            var replayed = Single(b, Item(NewId()));
            await CaseAsync(b, "replayed command", replayed, replayed with { Lean = false });
            await CaseAsync(b, "expired command", Single(b, Item(NewId()), lean: false, notAfter: DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds()));
            var taken = NewId();
            await CaseAsync(b, "id collision", Single(b, Item(taken)), Many(b, [Item(NewId()), Item(taken)], lean: false));
            await CaseAsync(b, "duplicate ids", Many(b, [Item(taken), Item(taken)], lean: false));
            await CaseAsync(b, "active key", Many(b, [Item(NewId()), Item(NewId(), akey: "k1")], lean: false), Single(b, Item(NewId(), akey: "k1"), lean: false));
            await CaseAsync(b, "window key", Single(b, Item(NewId(), wkey: "w1"), lean: false));
            await CaseAsync(b, "concurrency scope", Single(b, Item(NewId(), scope: true), lean: false));
            await CaseAsync(b, "rate scope", Single(b, Item(NewId(), rate: true), lean: false));
            await CaseAsync(b, "actor", Command(b, Operations.ManagementDispatch, [Item(NewId())], lean: false,
                actor: """{"subject":"ops","display":null,"scheme":"test","reason":"why"}"""));
            // 115 jobs: more keys than one call publishes, so the generic frame stores the intent and publishes it in batches.
            await CaseAsync(b, "beyond one call", Many(b, [.. Enumerable.Range(0, 115).Select(_ => Item(NewId()))], lean: false));
        }
        finally
        {
            await CloseAsync(b);
        }
    }

    [Fact]
    [Trait("Case", "LS-05")]
    public async Task An_add_interrupted_after_each_write_stores_the_generic_intent_and_publishes_the_same_keyspace()
    {
        var b = await OpenAsync("ls05");
        try
        {
            for (var n = 1; n < 64; n++)
            {
                await b.Lean.ResetAsync(b.Source);
                await b.Generic.ResetAsync(b.Source);
                var call = Many(b, [Item(NewId(), "qa"), Item(NewId(), "qb", notBefore: Later)]);
                var args = (RedisValue[])call.Args.Clone();
                args[0] = n;
                // Right after the call (before recovery): the same keys, but for the intent's bytes (its ops list fields in another order)
                // and nextevent, which the lean path writes with the revision in one HSET, so a failure in between leaves it unwritten.
                List<string> leanMid = [], genericMid = [];
                var leanGeneric = -1L;
                var lean = await b.Lean.RunAsync(args, call.Command, async () =>
                {
                    leanGeneric = await b.Lean.GenericCallsAsync();
                    leanMid = await b.Lean.DumpAsync("intent", "intentsha", "nextevent");
                });
                var generic = await b.Generic.RunAsync(args, call.Command, async () => genericMid = await b.Generic.DumpAsync("intent", "intentsha", "nextevent"));
                Assert.Equal(0, leanGeneric);
                // The same injected failure (or none) after the same write; then the same publication, resend reply and keyspace.
                Assert.Equal(generic.Select(r => b.Generic.Fold(string.Join(" | ", r))), lean.Select(r => b.Lean.Fold(string.Join(" | ", r))));
                Assert.Equal(genericMid.Select(b.Generic.Fold), leanMid.Select(b.Lean.Fold));
                Assert.Equal((await b.Generic.DumpAsync()).Select(b.Generic.Fold), (await b.Lean.DumpAsync()).Select(b.Lean.Fold));
                if (lean[0][0] != "ERR")
                {
                    Assert.True(n > 5, $"completed after {n} writes");
                    return;
                }
            }

            Assert.Fail("the add never completed");
        }
        finally
        {
            await CloseAsync(b);
        }
    }
}
