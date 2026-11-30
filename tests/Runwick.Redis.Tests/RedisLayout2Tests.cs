using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Redis.Store;
using StackExchange.Redis;

namespace Runwick.Redis.Tests;

/// <summary>
/// Stored-data cuts (docs/plans/redis-stored-data-design.md, 22 §3.1–§3.2, REDIS-23): finish receipts kept per call, and layout
/// revision 2 (attempt records packed at close, events packed per call with one entry per claimed attempt, no null fields). What
/// replies, management reads and the event feed show is unchanged; a layout-1 event row stays readable next to the packs.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "PF2-F")]
[Collection(nameof(RedisServerState))]
public sealed class RedisLayout2Tests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(DriverFixture F, TestClient C, IDatabase Db, string Prefix)> OpenAsync(string name, int jobs = 8)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        for (var i = 0; i < jobs; i++)
        {
            await c.Dispatcher.DispatchAsync(new PingJob("j" + i), cancellationToken: Ct);
        }

        return (f, c, (await RedisServer.AdminAsync()).GetDatabase(), RxClient.KeyPrefix(f.Application));
    }

    static IManagementQueryStore Reads(TestClient c) => c.Services.GetRequiredService<IManagementQueryStore>();

    static IJobControlStore Controls(TestClient c) => c.Services.GetRequiredService<IJobControlStore>();

    static async Task<List<LeaseHandle>> ClaimAsync(TestClient c, int n) =>
        [.. (await c.ReserveAndBeginAsync(n)).Value!.Outcomes.Select(o => o.Begun!.Lease.Handle)];

    /// <summary>The raw rows EventsSince returns (what GET /v1/events is built from), paged by <paramref name="limit"/>.</summary>
    static async Task<List<string>> FeedAsync(TestClient c, int limit)
    {
        var store = c.Services.GetRequiredService<RedisStore>();
        var rows = new List<string>();
        long after = 0;
        while (true)
        {
            var a = await store.Runner.ReadAsync(c.Application, RxScript.Read("events"), RxLane.Background, [after, limit], Ct);
            var page = a.Skip(3).Select(x => (string)x!).ToList();
            Assert.True(page.Count <= limit);
            if (page.Count == 0)
            {
                return rows;
            }

            rows.AddRange(page);
            after = JsonNode.Parse(page[^1])!["eventId"]!.GetValue<long>();
        }
    }

    // ------------------------------------------------------------------ (a) finish receipts per call

    [Fact]
    [Trait("Case", "L2-01")]
    public async Task A_finish_batch_keeps_one_receipt_per_call_and_every_resend_by_the_sender_replays_the_same_answer()
    {
        var (f, c, db, prefix) = await OpenAsync("l201");
        await using var _ = f;
        var leases = await ClaimAsync(c, 4);
        var items = leases.Take(3).Select((l, i) => c.FinishCommand(l, i == 2 ? AttemptOutcome.RetryableFailure : AttemptOutcome.Succeeded)).ToList();

        // The reply of the call is lost.
        var call = Guid.CreateVersion7();
        var drop = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(call));
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => c.FinishManyAsync(items, call));
        Assert.Equal(1, drop.Fired);

        // One receipt key for the call (field = item command id, "1|fp|NotAfter|decided|result") and one expiry entry; none per item.
        var key = prefix + "rcpt:" + RxClient.Hex(call) + ":f";
        var stored = (await db.HashGetAllAsync(key)).ToDictionary(e => (string)e.Name!, e => (string)e.Value!);
        Assert.Equal(items.Select(i => RxClient.Hex(i.CommandId)).Order(), stored.Keys.Order());
        Assert.All(stored.Values, v => Assert.Matches(@"^1\|[0-9a-f]{64}\|\d+\|\d+\|\{""~"":1,", v));
        Assert.All(items, i => Assert.False(db.KeyExists(prefix + "rcpt:" + RxClient.Hex(i.CommandId))));
        Assert.Equal(items.Max(i => i.NotAfter).ToUnixTimeMilliseconds() + 86_400_000,
            (long)(await db.SortedSetScoreAsync(prefix + "rcpt:exp:durable", RxClient.Hex(call) + ":f"))!);

        // The engine resolves each item alone (05 §12.5): each resend names the call and replays the answer; the marker is written.
        var alone = new List<StoreReply<FinishedAttempt>>();
        foreach (var item in items)
        {
            var r = await c.FinishAsync(item);
            Assert.Equal((StoreStatus.Applied, true), (r.Status, r.Replayed));
            Assert.True(await db.HashExistsAsync(key, "c:" + RxClient.Hex(item.CommandId)));
            alone.Add(r);
        }

        Assert.Equal(["succeeded", "succeeded", "retrying"], alone.Select(r => r.Value!.Disposition));

        // Resent inside another batch, and the same call resent whole: the same answers, byte for byte as the snapshot shows them.
        foreach (var again in new[] { await c.FinishManyAsync(items), await c.FinishManyAsync(items, call) })
        {
            Assert.All(again.Value!.Outcomes, o => Assert.Equal((StoreStatus.Applied, true), (o.Status, o.Replayed)));
            Assert.Equivalent(alone.Select(r => r.Value), again.Value.Outcomes.Select(o => o.Value), strict: true);
        }

        // A changed body under the same command id is a conflict, not a replay.
        var changed = items[0] with { Body = items[0].Body with { Outcome = AttemptOutcome.PermanentFailure } };
        Assert.Equal(StoreStatus.CommandConflict, (await c.FinishAsync(changed)).Status);

        // Another process never resends these finishes (it holds none of their leases); if it did, nothing is applied twice.
        var other = await f.OpenClient(configure: r => TestJobs.Register(r));
        var stranger = await other.FinishAsync(items[0]);
        Assert.False(stranger.Status == StoreStatus.Applied && !stranger.Replayed);
        var model = (await f.ReadCommittedSnapshot()).Model;
        Assert.Equal(3, model.Attempts.Count(a => items.Any(i => i.Body.Lease.AttemptId == a.AttemptId) && a.ClosedAt is not null));
        Assert.Equal(3, model.Receipts.Count(r => items.Any(i => i.CommandId == r.CommandId)));

        // A first send of a single Finish keeps its own receipt; a FinishAndClaim's finishes go in that call's key.
        var single = c.FinishCommand(leases[3], AttemptOutcome.Succeeded);
        Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(single)).Status);
        Assert.True(await db.KeyExistsAsync(prefix + "rcpt:" + RxClient.Hex(single.CommandId)));
    }

    // ------------------------------------------------------------------ (b), (e) events packed per call

    [Fact]
    [Trait("Case", "L2-02")]
    public async Task Events_are_stored_one_pack_per_call_and_the_feed_is_the_same_rows_whatever_the_page_size()
    {
        var (f, c, db, prefix) = await OpenAsync("l202");
        await using var _ = f;
        var leases = await ClaimAsync(c, 5);
        await c.FinishManyAsync([.. leases.Take(3).Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded))]);
        await c.FinishAsync(leases[3], AttemptOutcome.RetryableFailure, requestedDelay: TimeSpan.FromSeconds(30));
        await c.FinishAsync(leases[4], AttemptOutcome.UserCancelled);

        // 8 dispatches (8 calls, one event each), one claim of 5 (10 events, 5 entries), a FinishMany of 3 (3), two Finishes (2).
        var stored = (await db.HashGetAllAsync(prefix + "events:data")).ToDictionary(e => (string)e.Name!, e => (string)e.Value!);
        Assert.Equal(8 + 1 + 1 + 2, stored.Count);
        Assert.All(stored.Values, v => Assert.StartsWith("~1|", v, StringComparison.Ordinal));
        Assert.DoesNotContain(stored.Values, v => v.Contains("null", StringComparison.Ordinal));
        var claim = Assert.Single(stored.Values, v => v.Contains("\n~rs|", StringComparison.Ordinal));
        Assert.Equal(5, claim.Split('\n').Length - 1);
        var members = (await db.SortedSetRangeByScoreWithScoresAsync(prefix + "events")).ToList();
        Assert.Equal(stored.Keys.Order(), members.Select(m => (string)m.Element!).Order());
        Assert.All(members, m => Assert.Equal((double)long.Parse((string)m.Element!), m.Score));

        // Expanded, the rows are the layout-1 rows: ids 1..23 in order, as the harness's own expansion gives them.
        var feed = await FeedAsync(c, 1000);
        Assert.Equal(Enumerable.Range(1, 23).Select(i => (long)i), feed.Select(r => JsonNode.Parse(r)!["eventId"]!.GetValue<long>()));
        Assert.Equal(RedisEventRows.All(stored), feed);
        Assert.Equal(["attempt_reserved", "attempt_started"], feed.Skip(8).Take(2).Select(r => JsonNode.Parse(r)!["kind"]!.GetValue<string>()));
        Assert.All(feed, r => Assert.StartsWith("{\"actorId\":null,\"attemptId\":", r, StringComparison.Ordinal));
        for (var limit = 1; limit <= 12; limit++)
        {
            Assert.Equal(feed, await FeedAsync(c, limit));
        }

        // Through the store API (GET /v1/events): every event once, in order, from a cursor in the middle of a pack.
        var page = await Controls(c).EventsSinceAsync(c.Application, new EventCursor(0, 9), 4, Ct);
        Assert.Equal([10L, 11, 12, 13], page.Events.Select(e => e.EventId));
        Assert.Equal(["attempt_started", "attempt_reserved", "attempt_started", "attempt_reserved"], page.Events.Select(e => e.Kind));
    }

    // ------------------------------------------------------------------ (c) attempt records, and layout-1 event rows

    [Fact]
    [Trait("Case", "L2-03")]
    public async Task Attempts_are_packed_and_a_layout_1_event_row_reads_next_to_the_packs()
    {
        var (f, c, db, prefix) = await OpenAsync("l203", jobs: 3);
        await using var _ = f;
        var leases = await ClaimAsync(c, 3);
        var job = leases[0].JobId;
        var jobKey = prefix + "job:" + RxClient.Hex(job);
        Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(leases[0], AttemptOutcome.RetryableFailure, requestedDelay: TimeSpan.FromMilliseconds(1),
            error: new AttemptError("first", "System.Exception", "m", null))).Status);

        // The closed attempt is one field; the open attempt of another job has no a: fields at all.
        var fields = (await db.HashGetAllAsync(jobKey)).ToDictionary(e => (string)e.Name!, e => (string)e.Value!);
        var record = JsonNode.Parse(fields["a:" + RxClient.Hex(leases[0].AttemptId)])!.AsArray();
        Assert.Equal(13, record.Count);
        Assert.Equal(["retryable_failure", "retrying"], new[] { record[7]!.GetValue<string>(), record[8]!.GetValue<string>() });
        Assert.DoesNotContain(fields.Keys, k => k.EndsWith(":token", StringComparison.Ordinal) || k.EndsWith(":closedby", StringComparison.Ordinal));
        Assert.True(fields.ContainsKey("a:" + RxClient.Hex(leases[0].AttemptId) + ":error"));
        var open = (await db.HashGetAllAsync(prefix + "job:" + RxClient.Hex(leases[1].JobId))).Select(e => (string)e.Name!).ToList();
        Assert.Contains("ares", open);
        Assert.Contains("aauth", open);
        Assert.DoesNotContain(open, k => k.StartsWith("a:", StringComparison.Ordinal));

        // A layout-1 event row (still written when a call's events would not pack cleanly).
        var t = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
        var next = long.Parse((string)(await db.HashGetAsync(prefix + "meta", "nextevent"))!);
        var row = "{\"actorId\":\"ops\",\"attemptId\":null,\"commandId\":\"" + RxClient.Hex(Guid.NewGuid()) + "\",\"details\":{\"x\":1},\"eventId\":" + next
            + ",\"jobId\":null,\"kind\":\"queue_paused\",\"occurredAt\":" + t + "}";
        await db.HashSetAsync(prefix + "events:data", next.ToString(), row);
        await db.SortedSetAddAsync(prefix + "events", next.ToString(), next);
        await db.HashSetAsync(prefix + "meta", "nextevent", next + 1);

        // GetJob: the packed attempt with its values; the open-attempt reader shows the running job's attempt.
        var detail = (await Reads(c).GetJobAsync(c.Application, job, Ct)).Value!.Attempts.Single();
        Assert.Equal(leases[0].AttemptId, detail.AttemptId);
        Assert.Equal(("retryable_failure", "retrying", "first", 1), (detail.Outcome, detail.Disposition, detail.ErrorCode, detail.ExecutionNumber ?? -1));
        Assert.NotNull(detail.FinishedAt);
        var running = (await Reads(c).GetJobAsync(c.Application, leases[1].JobId, Ct)).Value!.Attempts.Single();
        Assert.Equal((leases[1].AttemptId, 1, (DateTimeOffset?)null), (running.AttemptId, running.ExecutionNumber ?? -1, running.FinishedAt));
        Assert.NotNull(running.AuthorizedAt);

        var model = (await f.ReadCommittedSnapshot()).Model;
        Assert.Equal(3, model.Attempts.Count);

        // The feed: the layout-1 row in its place among the packs, then new packs after it.
        await c.FinishAsync(leases[1], AttemptOutcome.Succeeded);
        var feed = await FeedAsync(c, 3);
        Assert.Equal(row, feed.Single(r => r.Contains("queue_paused", StringComparison.Ordinal)));
        Assert.Equal(Enumerable.Range(1, feed.Count).Select(i => (long)i), feed.Select(r => JsonNode.Parse(r)!["eventId"]!.GetValue<long>()));
        Assert.Equal("attempt_finished", JsonNode.Parse(feed[^1])!["kind"]!.GetValue<string>());
    }}
