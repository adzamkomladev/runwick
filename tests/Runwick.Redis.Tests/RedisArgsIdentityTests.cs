using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.Serialization;
using StackExchange.Redis;

namespace Runwick.Redis.Tests;

/// <summary>
/// Stage 7 Redis client cut B: the presized argument builder, cached policy JSON, constant empty headers, cached capabilities and the
/// reader-based dispatch receipt must give exactly what the earlier code gave. The earlier code is copied here as the reference.
/// </summary>
public sealed partial class RedisArgsIdentityTests
{
    [GeneratedRegex("\"id\":\"[0-9a-f]{32}\"")]
    private static partial Regex RandomId();

    static readonly RetryPolicy CustomRetry = new("linear", 1, "full", 250, 9_000);

    static DispatchItem Item(long? notBefore = null, long? timeout = null, RetryPolicy? retry = null, string? akey = null, string? wkey = null,
        bool scope = false, bool rate = false, Dictionary<string, string>? business = null, Dictionary<string, string>? diagnostic = null,
        JobScheduleInfo? schedule = null)
    {
        var policy = new ExecutionPolicy(4, timeout, retry ?? RetryPolicy.DefaultExecution, 2, RetryPolicy.DefaultUnstarted);
        var intent = new DispatchIntent("test.ping", 1, "json", 2, [.. "{\"x\":\"é\"}"u8, 0x00, 0xff], "qa", "medium", notBefore, [],
            rate ? [new ScopeRef("api", "k")] : [], akey, wkey, wkey is null ? null : 60_000, business ?? [], diagnostic ?? [], policy,
            Guid.CreateVersion7());
        var digests = new DispatchDigests(new byte[32], Enumerable.Repeat((byte)7, 32).ToArray(), new byte[32]);
        return new DispatchItem(intent, scope ? [new ScopeRequirement("resource", "r1", 1)] : [], digests)
        {
            Rates = rate ? [new RateRequirement("api", "k", 10, 1_000)] : [],
            Schedule = schedule,
        };
    }

    static IEnumerable<DispatchItem> Cases() =>
    [
        Item(),
        Item(timeout: 30_000),
        Item(notBefore: 1_800_000_000_000),
        Item(retry: CustomRetry),
        Item(akey: "a-1", wkey: "w \" é"),
        Item(scope: true, rate: true),
        Item(business: new() { ["b"] = "2", ["a"] = "é \"q\"" }, diagnostic: new() { ["trace"] = "t" }),
        Item(schedule: new JobScheduleInfo("nightly", DateTimeOffset.FromUnixTimeMilliseconds(1_000), DateTimeOffset.FromUnixTimeMilliseconds(900),
            DateTimeOffset.FromUnixTimeMilliseconds(1_000))),
        Item(schedule: new JobScheduleInfo("manual", default, default, default)),
    ];

    [Fact]
    public void Dispatch_arguments_are_byte_identical_to_the_list_builder()
    {
        var items = Cases().ToList();
        foreach (var batch in items.Select(i => (IReadOnlyList<DispatchItem>)[i]).Append(items))
        {
            var expected = OldArgs(batch, many: batch.Count > 1);
            var actual = new RedisValue[5 + RedisStore.ItemArgCount * batch.Count];
            actual[0] = "0";
            actual[1] = batch.Count > 1 ? "1" : "0";
            actual[2] = "initial";
            actual[3] = "";
            actual[4] = batch.Count;
            for (var k = 0; k < batch.Count; k++)
            {
                RedisStore.AddItemArgs(actual, 5 + k * RedisStore.ItemArgCount, batch[k]);
            }

            AssertSame(expected, actual);
        }
    }

    [Fact]
    public void Item_json_carries_the_same_policy_and_header_text()
    {
        foreach (var item in Cases())
        {
            var o = RedisStore.ItemJson(item);
            Assert.Equal(OldHeaders(item), o["headers"]!.GetValue<string>());
            Assert.Equal(OldPolicyJson(item.Intent.Policy.Retry).ToJsonString(), o["policy"]!["retry"]!.GetValue<string>());
            Assert.Equal(OldPolicyJson(item.Intent.Policy.UnstartedRetry).ToJsonString(), o["policy"]!["uretry"]!.GetValue<string>());
        }
    }

    [Fact]
    public void Frame_is_byte_identical_to_the_spread_frame()
    {
        var client = new RxClient(new ConfigurationOptions(), "app", 8) { FailAfter = 3 };
        var store = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        RxOp[] ops =
        [
            new("app", Guid.CreateVersion7(), Operations.Dispatch, notAfter, new byte[32], RxLane.Producer, 'c'),
            new("app", Guid.CreateVersion7(), RedisStore.DispatchGroupOperation, notAfter, null, RxLane.Producer, 'c', Guid.CreateVersion7()),
            new("app", Guid.CreateVersion7(), Operations.Renew, notAfter, null, RxLane.Renewal, 'd'),
        ];
        RedisValue[] args = ["0", "1", "initial", "", 2, new byte[] { 0, 0xff }];
        foreach (var harness in new[] { false, true })
        {
            var was = RxClient.HarnessMarker;
            RxClient.HarnessMarker = harness;
            try
            {
                foreach (var op in ops)
                {
                    AssertSame(OldFrame(client, op, store, args), client.Frame(op, store, args));
                    AssertSame(OldFrame(client, op, store), client.Frame(op, store));
                }
            }
            finally
            {
                RxClient.HarnessMarker = was;
            }
        }
    }

    [Theory]
    [InlineData("""{"jobId":"0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b","disposition":"Created","match":"None","policyDrift":false}""")]
    [InlineData("""{"policyDrift":true,"match":"Active","extra":{"a":[1,2]},"disposition":"Reused","jobId":"0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"}""")]
    [InlineData("""{"jobId":"0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5c","disposition":"Reus\u0065d","match":"None","policyDrift":true}""")]
    public void Dispatch_receipt_reads_the_same_from_text(string json) =>
        Assert.Equal(ReceiptCodec.ReadDispatch(JsonNode.Parse(json)!), ReceiptCodec.ReadDispatch(json));

    static void AssertSame(RedisValue[] expected, RedisValue[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var k = 0; k < expected.Length; k++)
        {
            var e = (byte[]?)expected[k];
            var a = (byte[]?)actual[k];
            if (e is not null && a is not null && RandomId().IsMatch(System.Text.Encoding.UTF8.GetString(e)))
            {
                // Scope and rate ids are fresh UUIDv7s on every build.
                e = System.Text.Encoding.UTF8.GetBytes(RandomId().Replace(System.Text.Encoding.UTF8.GetString(e), "\"id\":\"\""));
                a = System.Text.Encoding.UTF8.GetBytes(RandomId().Replace(System.Text.Encoding.UTF8.GetString(a), "\"id\":\"\""));
            }

            Assert.True(e.AsSpan().SequenceEqual(a), "argument " + k);
        }
    }

    // ---- the code before the cut

    static RedisValue[] OldFrame(RxClient client, RxOp op, Guid storeId, params RedisValue[] args)
    {
        var grouped = op.Operation == RedisStore.DispatchGroupOperation;
        var limits = grouped ? Operations.Dispatch : op.Operation;
        var floor = op.HasReceipt || grouped ? (long)Operations.RetentionFloor(limits).TotalMilliseconds : 0;
        var cap = (long)Operations.DeadlineCap(limits).TotalMilliseconds;
        var known = Hosting.RunwickRuntime.KnownCapabilities.Select(c => c.Key + "=" + c.Value.ToString(CultureInfo.InvariantCulture));
        RedisValue[] frame =
        [
            client.FailAfter, RxClient.Hex(op.ExpectedStoreId ?? storeId), op.Operation, RxClient.Hex(op.CommandId),
            op.Fingerprint is null ? "" : Convert.ToHexStringLower(op.Fingerprint), op.NotAfter.ToUnixTimeMilliseconds(), cap, floor,
            op.HasReceipt ? Operations.RetentionClass(op.Operation) : "", op.Gate.ToString(),
            string.Join(';', RxClient.HarnessMarker ? known.Append("rw:harness=1") : known),
        ];
        return [.. frame, .. args];
    }

    static RedisValue[] OldArgs(IReadOnlyList<DispatchItem> items, bool many)
    {
        var args = new List<RedisValue> { "0", many ? "1" : "0", "initial", "", items.Count };
        foreach (var item in items)
        {
            var i = item.Intent;
            var p = i.Policy;
            var extra = i.ActiveKey is null && i.WindowKey is null && item.Scopes.Count == 0 && item.Rates.Count == 0 ? "" : RedisStore.Json(new JsonObject
            {
                ["akey"] = i.ActiveKey, ["wkey"] = i.WindowKey, ["wms"] = i.WindowMs,
                ["biz"] = Convert.ToHexStringLower(item.Digests.Business), ["pol"] = Convert.ToHexStringLower(item.Digests.Policy),
                ["scopes"] = new JsonArray([.. item.Scopes.Select(s => (JsonNode?)new JsonObject
                {
                    ["kind"] = s.Kind, ["key"] = s.Key, ["capacity"] = s.Capacity, ["id"] = RxClient.Hex(Guid.CreateVersion7()),
                })]),
                ["rates"] = new JsonArray([.. item.Rates.Select(r => (JsonNode?)new JsonObject
                {
                    ["kind"] = r.Kind, ["key"] = r.Key, ["limit"] = r.Limit, ["window"] = r.WindowMs, ["id"] = RxClient.Hex(Guid.CreateVersion7()),
                })]),
            });
            args.Add(RxClient.Hex(i.ProposedJobId));
            args.Add(i.JobName);
            args.Add(i.PayloadVersion);
            args.Add(i.SerializerProfileId);
            args.Add(i.SerializerProfileVersion);
            args.Add(i.Queue);
            args.Add(i.Priority);
            args.Add(i.NotBeforeMs is { } notBefore ? notBefore : RedisValue.EmptyString);
            args.Add(OldHeaders(item));
            args.Add(p.MaxExecutions);
            args.Add(p.MaxConsecutiveUnstartedAbandonments);
            args.Add(p.ExecutionTimeoutMs is { } timeout ? timeout : RedisValue.EmptyString);
            args.Add(OldPolicyJson(p.Retry).ToJsonString());
            args.Add(OldPolicyJson(p.UnstartedRetry).ToJsonString());
            args.Add(extra);
            args.Add(i.PayloadUtf8);
        }

        return [.. args];
    }

    static JsonObject OldPolicyJson(RetryPolicy r) => new()
    {
        ["backoff"] = r.Backoff, ["evaluatorVersion"] = r.EvaluatorVersion, ["initialDelay"] = r.InitialDelayMs, ["jitterKind"] = r.JitterKind,
        ["maximumDelay"] = r.MaximumDelayMs,
    };

    static string OldHeaders(DispatchItem item)
    {
        static JsonObject Map(IReadOnlyDictionary<string, string> m)
        {
            var o = new JsonObject();
            foreach (var key in m.Keys.Order(StringComparer.Ordinal))
            {
                o[key] = m[key];
            }

            return o;
        }

        var headers = new JsonObject { ["business"] = Map(item.Intent.BusinessMetadata), ["diagnostic"] = Map(item.Intent.DiagnosticMetadata) };
        if (item.Schedule is { } s)
        {
            var manual = s.ScheduledAt == default;
            headers["schedule"] = new JsonObject
            {
                ["key"] = s.ScheduleName,
                ["scheduledAt"] = manual ? "__now__" : JsonValue.Create(s.ScheduledAt.ToUnixTimeMilliseconds()),
                ["coveredFrom"] = manual ? "__now__" : JsonValue.Create(s.CoveredFrom.ToUnixTimeMilliseconds()),
                ["coveredUntil"] = manual ? "__now__" : JsonValue.Create(s.CoveredUntil.ToUnixTimeMilliseconds()),
            };
        }

        return RedisStore.Json(headers);
    }
}
