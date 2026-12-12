using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;
using static Runwick.AspNetCore.Tests.WorkflowAccessSweepTests;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.AspNetCore.Tests;

/// <summary>A body with no declared length, as a chunked request arrives.</summary>
sealed class UnsizedContent(byte[] bytes) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

/// <summary>
/// WF15 (command safety), the access clauses of WF33, WF34 and WF38 and the generic routes of WF14, on the workflow routes of the management
/// API and on every store: what the HTTP layer and the session refuse, and that a refusal applies nothing.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowApiSafetyTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly System.Text.Json.JsonSerializerOptions Reflection = new() { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    static IEnumerable<KeyValuePair<string, Route>> Posts => Table.Where(r => r.Key.StartsWith("POST", StringComparison.Ordinal));

    static (HttpMethod Method, string Path) Split(string key) => (key.StartsWith("GET", StringComparison.Ordinal) ? HttpMethod.Get : HttpMethod.Post, key[(key.IndexOf(' ') + 1)..]);

    static string Text(JsonNode? n) => n?.ToJsonString() ?? "";

    static string? Code(JsonNode? body) => body?["code"]?.GetValue<string>();

    static object Pause(ApiRun run, long revision, int generation, string reason = "ops") =>
        new { commandId = Guid.CreateVersion7(), expectedRevision = revision, expectedGeneration = generation, reason };

    /// <summary>The run did not move: same state, revision, generation and pause flag.</summary>
    static async Task Unmoved(ApiWorld w, ApiRun run) =>
        Assert.Equal(("waiting", run.Revision, run.Generation, false), await w.PositionAsync(run));

    // ------------------------------------------------------------------ WF15: antiforgery

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF15")]
    public async Task A_browser_group_refuses_every_workflow_mutation_without_a_valid_antiforgery_token_and_applies_nothing(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfcsrf", both: false, browser: true);
        var h = w.A;
        var run = w.RunA;
        var basic = MgmtHost.Basic(Users.Admin, "pw-admin");

        // Basic is accepted over https only; the request is built by the host helper and moved to an https URL.
        HttpRequestMessage Req(HttpMethod method, string path, object? body, string? cookies = null, string? token = null)
        {
            var r = h.Request(method, path, null, body);
            r.RequestUri = new Uri("https://localhost" + h.Base + path);
            r.Headers.Authorization = basic;
            if (cookies is not null)
            {
                r.Headers.Add("Cookie", cookies);
            }

            if (token is not null)
            {
                r.Headers.Add("X-Runwick-Antiforgery", token);
            }

            return r;
        }

        var (status, issued, response) = await h.SendAsync(Req(HttpMethod.Get, "antiforgery", null));
        Assert.Equal(HttpStatusCode.OK, status);
        var token = issued!["token"]!.GetValue<string>();
        var cookies = string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));

        var bad = new List<string>();
        foreach (var (key, route) in Posts)
        {
            var (method, _) = Split(key);
            foreach (var (label, tokenValue) in new (string, string?)[] { ("no token", null), ("bad token", "not-a-token") })
            {
                var (path, body) = route.Build(run);
                var answer = await h.SendAsync(Req(method, path, body, cookies, tokenValue));
                if (answer.Status != HttpStatusCode.BadRequest || Code(answer.Body) != "antiforgery_invalid")
                {
                    bad.Add($"{key} {label}: {(int)answer.Status} {Code(answer.Body)}");
                }
            }

            var (okPath, okBody) = route.Build(run);
            var allowed = await h.SendAsync(Req(method, okPath, okBody, cookies, token));
            if (Code(allowed.Body) == "antiforgery_invalid")
            {
                bad.Add($"{key} with a valid token was refused as antiforgery");
            }
        }

        Assert.Empty(bad);

        // A read needs no token; a mutation that would apply (the right revision) does not without one, and does with one.
        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync(Req(HttpMethod.Get, $"workflows/{run.Id}", null))).Status);
        var pause = Pause(run, run.Revision, run.Generation);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.SendAsync(Req(HttpMethod.Post, $"workflows/{run.Id}/pause", pause, cookies))).Status);
        await Unmoved(w, run);
        var applied = await h.SendAsync(Req(HttpMethod.Post, $"workflows/{run.Id}/pause", pause, cookies, token));
        Assert.True(applied.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, applied.Status + " " + Code(applied.Body));
        Assert.True((await w.PositionAsync(run)).Paused);
        Assert.Equal(1, await w.F.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'workflow' AND operation = 'WorkflowPause'"));
    }

    // ------------------------------------------------------------------ WF15: content type, size, chunking, JSON shape

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF15")]
    public async Task Content_type_oversize_chunked_and_malformed_bodies_are_refused_before_any_workflow_command_applies(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfbody", both: false);
        var h = w.A;
        var run = w.RunA;
        var big = new string('x', 400_000);
        var bad = new List<string>();

        async Task Expect(string label, string key, HttpContent content, HttpStatusCode status, string code)
        {
            var (built, _) = Table[key].Build(run);
            var request = new HttpRequestMessage(HttpMethod.Post, h.Base + built) { Content = content };
            request.Headers.Add("X-Test-User", Users.Admin);
            var answer = await h.SendAsync(request);
            if (answer.Status != status || Code(answer.Body) != code)
            {
                bad.Add($"{key} {label}: {(int)answer.Status} {Code(answer.Body)}, expected {(int)status} {code}");
            }
        }

        foreach (var key in Posts.Select(p => p.Key))
        {
            await Expect("text/plain", key, new StringContent("""{"reason":"x"}""", Encoding.UTF8, "text/plain"), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
            await Expect("form", key, new StringContent("reason=x", Encoding.UTF8, "application/x-www-form-urlencoded"), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
            await Expect("over the limit", key, new StringContent($$"""{"reason":"{{big}}"}""", Encoding.UTF8, "application/json"), HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
            var chunked = new UnsizedContent(Encoding.UTF8.GetBytes($$"""{"reason":"{{big}}"}"""));
            chunked.Headers.ContentType = new("application/json");
            await Expect("chunked over the limit", key, chunked, HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
            await Expect("not JSON", key, new StringContent("{bad", Encoding.UTF8, "application/json"), HttpStatusCode.BadRequest, "invalid_request");
            var unsizedBad = new UnsizedContent(Encoding.UTF8.GetBytes("{bad"));
            unsizedBad.Headers.ContentType = new("application/json");
            await Expect("chunked, not JSON", key, unsizedBad, HttpStatusCode.BadRequest, "invalid_request");
        }

        Assert.Empty(bad);
        await Unmoved(w, run);

        // What would apply (the right position) does not when its body is refused, and a chunked body inside the limit is read like any other.
        var pause = Pause(run, run.Revision, run.Generation);
        var json = System.Text.Json.JsonSerializer.Serialize(pause, Reflection);
        async Task<HttpStatusCode> Send(HttpContent content)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, h.Base + $"workflows/{run.Id}/pause") { Content = content };
            request.Headers.Add("X-Test-User", Users.Admin);
            return (await h.SendAsync(request)).Status;
        }

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Send(new StringContent(json, Encoding.UTF8, "text/plain")));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Send(new StringContent(json[..^1] + $$""","pad":"{{big}}"}""", Encoding.UTF8, "application/json")));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(new StringContent(json[..^1], Encoding.UTF8, "application/json")));
        await Unmoved(w, run);
        var inside = new UnsizedContent(Encoding.UTF8.GetBytes(json));
        inside.Headers.ContentType = new("application/json");
        Assert.True(await Send(inside) is HttpStatusCode.OK or HttpStatusCode.Accepted);
        Assert.True((await w.PositionAsync(run)).Paused);

        // A start refused for its size creates no run.
        var business = "big-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await h.PostAsync("workflows:start", Users.Admin, new
        {
            commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "p" }, businessId = business, pad = big,
        })).Status);
        Assert.Empty((await h.PostAsync("workflows:lookup", Users.Admin, new { name = "test.api", businessId = business })).Body!["items"]!.AsArray());
    }

    // ------------------------------------------------------------------ WF15: grants revoked mid-session

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF15")]
    public async Task A_grant_revoked_between_two_calls_stops_the_next_workflow_mutation_at_once(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfrevoke", both: false);
        var h = w.A;
        var run = w.RunA;
        var bad = new List<string>();
        foreach (var (key, route) in Posts)
        {
            var (method, _) = Split(key);
            var needs = route.Needs.Select(n => n.Permission).Distinct().ToArray();
            var user = "u-" + Guid.NewGuid().ToString("N")[..8];
            h.Grants[user] = [.. needs.Select(p => Grant(p))];
            var (path, body) = route.Build(run);
            var before = await h.SendAsync(h.Request(method, path, user, body));
            if (before.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || Code(before.Body) == "workflow_not_found")
            {
                bad.Add($"{key}: refused before the revoke: {(int)before.Status} {Code(before.Body)}");
            }

            // Each needed grant revoked alone, then all: the next call is a 403 (or, on the bulk routes, an item that is forbidden).
            foreach (var revoked in needs.Select(n => (string?)n).Append(null))
            {
                h.Grants[user] = revoked is null ? [] : [.. needs.Where(n => n != revoked).Select(p => Grant(p))];
                (path, body) = route.Build(run);
                var after = await h.SendAsync(h.Request(method, path, user, body));
                var refused = after.Status == HttpStatusCode.Forbidden
                    || (route.Shape is Shape.Bulk or Shape.BulkPreview && after.Status == HttpStatusCode.OK && after.Body!["items"]![0]!["status"]!.GetValue<string>() == "forbidden");
                if (!refused)
                {
                    bad.Add($"{key}: still answered {(int)after.Status} {Code(after.Body)} after revoking {revoked ?? "everything"}");
                }
            }
        }

        Assert.Empty(bad);
        await Unmoved(w, run);

        // A pause that would apply is refused once its grant is gone, and applies again when the grant returns.
        var user2 = "u-pause";
        h.Grants[user2] = [Grant(P.WorkflowsRead), Grant(P.WorkflowsPause)];
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"workflows/{run.Id}/pause", user2, Pause(run, run.Revision + 9, run.Generation))).Status);
        h.Grants[user2] = [Grant(P.WorkflowsRead)];
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync($"workflows/{run.Id}/pause", user2, Pause(run, run.Revision, run.Generation))).Status);
        await Unmoved(w, run);
        h.Grants[user2] = [Grant(P.WorkflowsRead), Grant(P.WorkflowsPause)];
        var applied = await h.PostAsync($"workflows/{run.Id}/pause", user2, Pause(run, run.Revision, run.Generation));
        Assert.True(applied.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, applied.Status + " " + Code(applied.Body));
        Assert.True((await w.PositionAsync(run)).Paused);
    }

    // ------------------------------------------------------------------ WF15: rate exhaustion

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF15")]
    public async Task Rate_exhaustion_refuses_the_next_workflow_request_with_retry_after_and_applies_nothing(StoreKind kind)
    {
        // One request a minute per kind and caller: the first spends the burst, the second is refused.
        await using var w = await ApiWorld.StartAsync(kind, "wfrate", both: false, options: o => (o.ReadsPerMinute, o.MutationsPerMinute, o.RevealsPerMinute) = (1, 1, 1));
        var h = w.A;
        var run = w.RunA;
        var bad = new List<string>();
        foreach (var (key, route) in Table)
        {
            var (method, _) = Split(key);
            var user = "rl-" + Guid.NewGuid().ToString("N")[..8];
            h.Grants[user] = Users.All;
            var (path, body) = route.Build(run);
            var first = await h.SendAsync(h.Request(method, path, user, body));
            (path, body) = route.Build(run);
            var second = await h.SendAsync(h.Request(method, path, user, body));
            if (first.Status == HttpStatusCode.TooManyRequests)
            {
                bad.Add($"{key}: the first request was already limited");
            }

            if (second.Status != HttpStatusCode.TooManyRequests || Code(second.Body) != "rate_limited" || !second.Response.Headers.Contains("Retry-After"))
            {
                bad.Add($"{key}: second {(int)second.Status} {Code(second.Body)}");
            }
        }

        Assert.Empty(bad);

        // A limited command is never applied: the second pause carries the right position and still does not apply.
        var user2 = "rl-pause";
        h.Grants[user2] = Users.All;
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"workflows/{run.Id}/pause", user2, Pause(run, run.Revision + 9, run.Generation))).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await h.PostAsync($"workflows/{run.Id}/pause", user2, Pause(run, run.Revision, run.Generation))).Status);
        await Unmoved(w, run);

        // And a limited start makes no run.
        var user3 = "rl-start";
        h.Grants[user3] = Users.All;
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync("workflows:start", user3, new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "a" }, businessId = "rl-a" })).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await h.PostAsync("workflows:start", user3, new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "b" }, businessId = "rl-b" })).Status);
        Assert.Empty((await h.PostAsync("workflows:lookup", Users.Admin, new { name = "test.api", businessId = "rl-b" })).Body!["items"]!.AsArray());
    }

    // ------------------------------------------------------------------ WF15: the same command ID with another intent

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF15")]
    [Trait("Case", "WF03")]
    public async Task A_command_ID_reused_for_another_intent_applies_nothing_and_never_replaces_the_first(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfintent", both: false);
        var h = w.A;
        var run = w.RunA;
        var admin = Users.Admin;

        // A pause under command X applies once; X sent again as a cancel, a resume or a wake (different intent) applies none of them; the same pause replays.
        var x = Guid.CreateVersion7();
        object Body(long revision) => new { commandId = x, expectedRevision = revision, expectedGeneration = run.Generation, reason = "ops", acknowledge = true, waitId = run.WaitId };
        var pause = await h.PostAsync($"workflows/{run.Id}/pause", admin, Body(run.Revision));
        Assert.True(pause.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, pause.Status + " " + Code(pause.Body));
        var after = await w.PositionAsync(run);
        Assert.True(after.Paused);
        foreach (var action in new[] { "cancel", "resume", "wake" })
        {
            var other = await h.PostAsync($"workflows/{run.Id}/{action}", admin, Body(after.Revision));
            Assert.True(other.Status == HttpStatusCode.Conflict, $"{action} under the pause's command ID answered {(int)other.Status} {Code(other.Body)}");
            Assert.Equal(after, await w.PositionAsync(run));
        }

        var replay = await h.PostAsync($"workflows/{run.Id}/pause", admin, Body(run.Revision));
        Assert.Equal((HttpStatusCode.OK, true), (replay.Status, replay.Body!["replayed"]!.GetValue<bool>()));
        var reworded = await h.PostAsync($"workflows/{run.Id}/pause", admin, new { commandId = x, expectedRevision = run.Revision, expectedGeneration = run.Generation, reason = "another reason" });
        Assert.True(reworded.Status == HttpStatusCode.Conflict, $"a pause with another reason answered {(int)reworded.Status} {Code(reworded.Body)}");
        Assert.Equal(after, await w.PositionAsync(run));
        Assert.Equal(1, await w.F.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'workflow' AND command_id = @c", ("c", x)));

        // A start under command Y for one workflow input is not reused for another: one run, the first input.
        var y = Guid.CreateVersion7();
        var first = await h.PostAsync("workflows:start", admin, new { commandId = y, name = "test.api", input = new { order = "first" }, businessId = "intent-1" });
        Assert.Equal(HttpStatusCode.Created, first.Status);
        var changed = await h.PostAsync("workflows:start", admin, new { commandId = y, name = "test.api", input = new { order = "second" }, businessId = "intent-1" });
        Assert.True(changed.Status == HttpStatusCode.Conflict, $"a start with another input under the same command ID answered {(int)changed.Status} {Code(changed.Body)}");
        Assert.Equal("command_conflict", Code(changed.Body));

        // Y for the same input under another business ID is refused too (24 §14.1), and makes no second run; the first request still replays.
        var elsewhere = await h.PostAsync("workflows:start", admin, new { commandId = y, name = "test.api", input = new { order = "first" }, businessId = "intent-2" });
        Assert.True(elsewhere.Status == HttpStatusCode.Conflict, $"a start under another business ID with the same command ID answered {(int)elsewhere.Status} {Code(elsewhere.Body)}");
        Assert.Equal("command_conflict", Code(elsewhere.Body));
        Assert.Empty((await h.PostAsync("workflows:lookup", admin, new { name = "test.api", businessId = "intent-2" })).Body!["items"]!.AsArray());
        var resent = await h.PostAsync("workflows:start", admin, new { commandId = y, name = "test.api", input = new { order = "first" }, businessId = "intent-1" });
        Assert.Equal((HttpStatusCode.OK, "reused", first.Body!["runId"]!.GetValue<string>()),
            (resent.Status, resent.Body!["disposition"]!.GetValue<string>(), resent.Body!["runId"]!.GetValue<string>()));

        // A signal message sent again with another payload is a duplicate: the first payload is the one the run reads.
        var released = await h.PostAsync($"workflows/{run.Id}/resume", admin, new { commandId = Guid.CreateVersion7(), expectedRevision = (await w.PositionAsync(run)).Revision, expectedGeneration = run.Generation });
        Assert.Equal(HttpStatusCode.OK, released.Status);
        var one = await h.PostAsync($"workflows/{run.Id}/signal", admin, new { eventName = "approval", messageId = "m-intent", payload = "yes" });
        var two = await h.PostAsync($"workflows/{run.Id}/signal", admin, new { eventName = "approval", messageId = "m-intent", payload = "no" });
        Assert.Equal((HttpStatusCode.Accepted, "accepted"), (one.Status, one.Body!["disposition"]!.GetValue<string>()));
        Assert.Equal("duplicate", two.Body!["disposition"]!.GetValue<string>());
        await Runwick.Harness.Engine.WorkerHost.WaitUntil(() =>
            h.GetAsync($"workflows/{run.Id}", admin).GetAwaiter().GetResult().Body?["run"]?["state"]?.GetValue<string>() == "completed", ApiWorld.Long, "completed");
        Assert.Equal("ch-7:yes", (await h.PostAsync($"workflows/{run.Id}/payload:reveal", admin, new { target = "result", reason = "check" })).Body!["value"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ WF33: edit and rerun

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF33")]
    public async Task Edit_and_rerun_needs_start_on_the_destination_queue_and_never_reveals_the_source_without_its_grant(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfedit");
        var (a, b) = (w.A, w.B!);
        var source = await w.CompleteAsync("order-C", "secret-in-9f3");
        var before = await w.PositionAsync(source);
        Assert.Equal("completed", before.State);
        var list = async () => (await a.GetAsync("workflows/stats", Users.Admin)).Body!["total"]!.GetValue<long>();
        var total = await list();
        var reveals = () => w.F.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'workflow' AND operation = 'RevealPayload'");

        // The editor may read, edit and start, but not read payloads: the source input stays behind its own grant.
        var editor = "editor";
        foreach (var h in new[] { a, b })
        {
            h.Grants[editor] = [Grant(P.WorkflowsRead), Grant(P.WorkflowsEditAndRerun), Grant(P.WorkflowsStart)];
            h.Grants["wrong-dest"] = [Grant(P.WorkflowsRead), Grant(P.WorkflowsEditAndRerun), Grant(P.WorkflowsStart, ApiWorld.BQueue)];
        }

        var denied = await a.PostAsync($"workflows/{source.Id}/payload:reveal", editor, new { target = "input", reason = "peek" });
        Assert.Equal((HttpStatusCode.Forbidden, "forbidden"), (denied.Status, Code(denied.Body)));
        Assert.Equal(0, await reveals());

        object Edit(string input, Guid? command = null, string? business = null) => new
        {
            commandId = command ?? Guid.CreateVersion7(), expectedRevision = before.Revision, expectedGeneration = before.Generation, acknowledge = true,
            input = new { order = input }, businessId = business, reason = "fix",
        };

        // A denied destination: Start covers wf-b only, and host A's new run would land on default. Nothing is made and nothing changes.
        var wrong = await a.PostAsync($"workflows/{source.Id}/edit-and-rerun", "wrong-dest", Edit("new-input-7"));
        Assert.Equal((HttpStatusCode.Forbidden, "forbidden"), (wrong.Status, Code(wrong.Body)));
        Assert.DoesNotContain("edit-and-rerun", (await a.GetAsync($"workflows/{source.Id}", "wrong-dest")).Body!["allowedActions"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(total, await list());
        Assert.Equal(before, await w.PositionAsync(source));

        // Invalid input is refused before anything is made.
        var invalid = await a.PostAsync($"workflows/{source.Id}/edit-and-rerun", editor, new
        {
            commandId = Guid.CreateVersion7(), expectedRevision = before.Revision, expectedGeneration = before.Generation, acknowledge = true, input = new { order = new { x = 1 } },
        });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_input"), (invalid.Status, Code(invalid.Body)));
        Assert.Equal(total, await list());

        // The valid edit makes exactly one run; no value of either input reaches the answer, the source or the new run's views.
        var command = Guid.CreateVersion7();
        var made = await a.PostAsync($"workflows/{source.Id}/edit-and-rerun", editor, Edit("new-input-7", command));
        Assert.True(made.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, made.Status + " " + Code(made.Body));
        var newRun = Guid.Parse(made.Body!["newRunId"]!.GetValue<string>());
        Assert.Equal(total + 1, await list());
        foreach (var path in new[] { $"workflows/{newRun}", $"workflows/{newRun}/steps", $"workflows/{newRun}/history", $"workflows/{source.Id}", $"workflows/{source.Id}/steps", $"workflows/{source.Id}/history" })
        {
            var text = Text((await a.GetAsync(path, editor)).Body) + Text(made.Body);
            Assert.DoesNotContain("secret-in-9f3", text, StringComparison.Ordinal);
            Assert.DoesNotContain("new-input-7", text, StringComparison.Ordinal);
        }

        Assert.Equal((HttpStatusCode.Forbidden, 0L), ((await a.PostAsync($"workflows/{newRun}/payload:reveal", editor, new { target = "input", reason = "peek" })).Status, await reveals()));

        // The original is intact: same state and generation, one history row (a revision step) for the one applied command (24 §13.5); the admin reads both inputs from their own reveals.
        var moved = await w.PositionAsync(source);
        Assert.Equal((before.State, before.Generation, before.Revision + 1), (moved.State, moved.Generation, moved.Revision));
        Assert.Contains("secret-in-9f3", Text((await a.PostAsync($"workflows/{source.Id}/payload:reveal", Users.Admin, new { target = "input", reason = "audit" })).Body));
        Assert.Contains("new-input-7", Text((await a.PostAsync($"workflows/{newRun}/payload:reveal", Users.Admin, new { target = "input", reason = "audit" })).Body));

        // A resend of the same submission is the same run; another input under its command ID makes no second one.
        var again = await a.PostAsync($"workflows/{source.Id}/edit-and-rerun", editor, Edit("new-input-7", command));
        Assert.Equal((HttpStatusCode.OK, newRun.ToString(), true), (again.Status, again.Body!["newRunId"]!.GetValue<string>(), again.Body!["replayed"]!.GetValue<bool>()));
        var changed = await a.PostAsync($"workflows/{source.Id}/edit-and-rerun", editor, Edit("new-input-8", command));
        Assert.True(changed.Status == HttpStatusCode.Conflict, $"{(int)changed.Status} {Code(changed.Body)}");
        Assert.Equal(total + 1, await list());

        // On host B the same caller's Start does cover the destination.
        var onB = await b.PostAsync($"workflows/{source.Id}/edit-and-rerun", "wrong-dest", new
        {
            commandId = Guid.CreateVersion7(), expectedRevision = moved.Revision, expectedGeneration = before.Generation, acknowledge = true, input = new { order = "from-b" },
        });
        Assert.True(onB.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, onB.Status + " " + Code(onB.Body));
        Assert.Equal("wf-b", (await b.GetAsync($"workflows/{onB.Body!["newRunId"]!.GetValue<string>()}", Users.Admin)).Body!["run"]!["queue"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ WF34: an action nothing registered

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF34")]
    public async Task A_compensation_for_an_action_no_handler_registered_is_refused_and_runs_nothing(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfundo", both: false);
        var h = w.A;
        var done = await w.CompleteAsync("order-U");
        var before = await w.PositionAsync(done);
        var history = (await h.GetAsync($"workflows/{done.Id}/history", Users.Admin)).Body!["items"]!.AsArray().Count;
        Assert.Equal(0, await w.F.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'workflow' AND operation = 'WorkflowCompensate'"));

        // The step exists and was saved, but the workflow declared no undo for it: the command is refused, not run.
        var request = new
        {
            commandId = Guid.CreateVersion7(), expectedRevision = before.Revision, expectedGeneration = before.Generation, acknowledge = true, reason = "undo it",
            steps = new[] { done.StepId },
        };
        var refused = await h.PostAsync($"workflows/{done.Id}/compensate", Users.Admin, request);
        Assert.Equal((HttpStatusCode.BadRequest, "workflow_compensation_unregistered"), (refused.Status, Code(refused.Body)));
        Assert.Equal(before, await w.PositionAsync(done));
        Assert.Equal(history, (await h.GetAsync($"workflows/{done.Id}/history", Users.Admin)).Body!["items"]!.AsArray().Count);
        Assert.Equal(0, await w.F.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'workflow' AND operation = 'WorkflowCompensate'"));
        var detail = (await h.GetAsync($"workflows/{done.Id}", Users.Admin)).Body!;
        Assert.DoesNotContain("compensate", detail["allowedActions"]!.AsArray().Select(x => x!.GetValue<string>()));

        // Naming a step the run never had is refused the same way; so is an empty or repeated list.
        foreach (var steps in new[] { new[] { "no-such-step" }, [], new[] { done.StepId, done.StepId } })
        {
            var other = await h.PostAsync($"workflows/{done.Id}/compensate", Users.Admin, new
            {
                commandId = Guid.CreateVersion7(), expectedRevision = before.Revision, expectedGeneration = before.Generation, acknowledge = true, reason = "undo it", steps,
            });
            Assert.True(other.Status is HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.NotFound, $"{(int)other.Status} {Code(other.Body)}");
        }

        Assert.Equal(before, await w.PositionAsync(done));
        Assert.Equal(history, (await h.GetAsync($"workflows/{done.Id}/history", Users.Admin)).Body!["items"]!.AsArray().Count);
    }

    // ------------------------------------------------------------------ WF38: a signal the application does not allow

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF38")]
    public async Task A_management_signal_the_wait_does_not_allow_is_refused_on_both_routes_and_stores_nothing(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfsignal");
        var (a, b) = (w.A, w.B!);
        var run = w.RunA;
        var store = a.App.Services.GetRequiredService<IWorkflowStore>();
        async Task<int> Inbox() => (await store.ReadRunAsync(run.Id, Ct))!.Inbox.Count;
        a.Grants["signaller"] = [Grant(P.WorkflowsRead), Grant(P.WorkflowsSignal)];
        a.Grants["reader"] = [Grant(P.WorkflowsRead)];
        a.Grants["signal-b"] = [Grant(P.WorkflowsRead), Grant(P.WorkflowsSignal, ApiWorld.BQueue)];
        a.Grants["hidden"] = [Grant(P.WorkflowsRead, ApiWorld.BQueue), Grant(P.WorkflowsSignal, ApiWorld.BQueue)];

        async Task<(HttpStatusCode Status, string? Code)> Send(string user, object body, bool byBusiness)
        {
            var r = byBusiness ? await a.PostAsync("workflows:signal", user, body) : await a.PostAsync($"workflows/{run.Id}/signal", user, body);
            return (r.Status, Code(r.Body));
        }

        object Signal(string eventName = "approval", string messageId = "m-bad", object? payload = null, string? waitId = null, bool business = false) => new
        {
            name = business ? "test.api" : null, businessId = business ? run.BusinessId : null, eventName, messageId, payload = payload ?? "ok", waitId,
        };

        foreach (var byBusiness in new[] { false, true })
        {
            // The wait declared a string: an object is not that contract, whoever sends it.
            Assert.Equal((HttpStatusCode.BadRequest, "workflow_signal_type_mismatch"), await Send("signaller", Signal(payload: new { n = 1 }, business: byBusiness), byBusiness));
            // A wait that is not the one named, or an event that is not allowed, never stores.
            Assert.Equal((HttpStatusCode.Conflict, "stale_wait"), await Send("signaller", Signal("other-event", "m-x", waitId: run.WaitId, business: byBusiness), byBusiness));
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), await Send("signaller", Signal("bad event name!", "m-y", business: byBusiness), byBusiness));
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), await Send("signaller", Signal(messageId: "", business: byBusiness), byBusiness));
            // Without the grant, or with it on another queue, the application's rule is not reachable at all.
            Assert.Equal((HttpStatusCode.Forbidden, "forbidden"), await Send("reader", Signal(business: byBusiness), byBusiness));
            Assert.Equal((HttpStatusCode.Forbidden, "forbidden"), await Send("signal-b", Signal(business: byBusiness), byBusiness));
            Assert.Equal((HttpStatusCode.NotFound, "workflow_not_found"), await Send("hidden", Signal(business: byBusiness), byBusiness));
        }

        Assert.Equal(0, await Inbox());
        Assert.Equal("waiting", (await w.PositionAsync(run)).State);

        // A payload over the signal limit is refused before it is read; the start-intent job cannot carry a signal around the rule.
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await a.PostAsync($"workflows/{run.Id}/signal", "signaller", Signal(payload: new string('x', 70_000)))).Status);
        Assert.Equal(0, await Inbox());

        // The permitted signal still gets through, once, and the run completes with it.
        Assert.Equal(HttpStatusCode.Accepted, (await a.PostAsync($"workflows/{run.Id}/signal", "signaller", Signal(messageId: "m-ok", payload: "yes", waitId: run.WaitId))).Status);
        await Runwick.Harness.Engine.WorkerHost.WaitUntil(() => a.GetAsync($"workflows/{run.Id}", Users.Admin).GetAwaiter().GetResult().Body?["run"]?["state"]?.GetValue<string>() == "completed",
            ApiWorld.Long, "completed");
        Assert.Equal("ch-7:yes", (await a.PostAsync($"workflows/{run.Id}/payload:reveal", Users.Admin, new { target = "result", reason = "check" })).Body!["value"]!.GetValue<string>());
        _ = b;
    }

    // ------------------------------------------------------------------ WF14: the generic routes around workflows

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF14")]
    public async Task Generic_job_routes_workers_events_and_audit_never_reach_an_activation_job_or_a_run(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfgeneric");
        var (a, b) = (w.A, w.B!);
        var admin = Users.Admin;
        var (runA, runB) = (w.RunA, w.RunB!);
        // An audited reveal on run A, so the audit feed holds a workflow row to hide.
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsync($"workflows/{runA.Id}/payload:reveal", admin, new { target = "input", reason = "seed" })).Status);

        var jobsOnly = "jobs-only";
        var child = "child";
        var viewer = Users.Viewer;
        foreach (var h in new[] { a, b })
        {
            h.Grants[jobsOnly] = [.. P.All.Where(p => !P.Workflows.Contains(p)).Select(p => Grant(p))];
            h.Grants[child] = [.. P.All.Where(p => !P.Workflows.Contains(p)).Select(p => Grant(p)), Grant(P.WorkflowsRead, ApiWorld.BQueue)];
        }

        // The activation job of each run, found through the one grant that links them.
        async Task<(Guid Job, JsonNode Detail)> Activation(ApiRun run)
        {
            foreach (var item in (await a.GetAsync("jobs?jobName=" + WorkflowActivation.Name + "&limit=50", admin)).Body!["items"]!.AsArray())
            {
                var id = item!["jobId"]!.GetValue<string>();
                var detail = (await a.GetAsync($"jobs/{id}", admin)).Body!;
                if (detail["workflowRunId"]?.GetValue<string>() == run.Id.ToString())
                {
                    return (Guid.Parse(id), detail);
                }
            }

            throw new InvalidOperationException("no activation job for the run");
        }

        var (jobA, detailA) = await Activation(runA);
        var (jobB, _) = await Activation(runB);
        var generation = detailA["job"]!["generation"]!.GetValue<int>();
        var revision = detailA["job"]!["revision"]!.GetValue<long>();
        var attempt = detailA["attempts"]!.AsArray()[0]!["attemptId"]!.GetValue<string>();
        var jobAudit = () => w.F.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'job'");
        var attemptAudit = () => w.F.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'attempt'");

        // Every generic control, bulk control and reveal on the activation job is refused with the workflow code and applies nothing.
        object Control() => new { commandId = Guid.CreateVersion7(), expectedGeneration = generation, expectedRevision = revision, reason = "x" };
        foreach (var action in new[] { "cancel", "retry", "rerun" })
        {
            var r = await a.PostAsync($"jobs/{jobA}/{action}", admin, Control());
            Assert.Equal((HttpStatusCode.Conflict, "workflow_activation_job"), (r.Status, Code(r.Body)));
        }

        foreach (var bulk in new[] { "jobs:cancel", "jobs:retry" })
        {
            var r = await a.PostAsync(bulk, admin, new { reason = "x", items = new[] { new { jobId = jobA, commandId = Guid.CreateVersion7(), expectedGeneration = generation, expectedRevision = revision } } });
            Assert.Equal(HttpStatusCode.OK, r.Status);
            Assert.Equal(("rejected", "workflow_activation_job"), (r.Body!["items"]![0]!["status"]!.GetValue<string>(), r.Body["items"]![0]!["code"]!.GetValue<string>()));
        }

        var payload = await a.PostAsync($"jobs/{jobA}/payload:reveal", admin, new { reason = "peek" });
        Assert.Equal((HttpStatusCode.Conflict, "workflow_activation_job"), (payload.Status, Code(payload.Body)));
        var error = await a.PostAsync($"attempts/{attempt}/error:reveal", admin, new { reason = "peek" });
        Assert.Equal((HttpStatusCode.Conflict, "workflow_activation_job"), (error.Status, Code(error.Body)));
        var dispatch = await a.PostAsync("jobs:dispatch", admin, new { commandId = Guid.CreateVersion7(), jobName = WorkflowStartIntent.Name, payload = new { workflow = "test.api", input = new { order = "z" } } });
        Assert.Equal((HttpStatusCode.Conflict, "workflow_activation_job"), (dispatch.Status, Code(dispatch.Body)));
        Assert.Equal((0L, 0L), (await jobAudit(), await attemptAudit()));
        var after = (await a.GetAsync($"jobs/{jobA}", admin)).Body!["job"]!;
        Assert.Equal((generation, revision), (after["generation"]!.GetValue<int>(), after["revision"]!.GetValue<long>()));
        Assert.Equal(("waiting", runA.Revision), ((await w.PositionAsync(runA)).State, (await w.PositionAsync(runA)).Revision));

        // The link from a job to its run is shown only to a caller who may read that run; nothing else in a job view names a run.
        Assert.Equal(runA.Id.ToString(), detailA["workflowRunId"]!.GetValue<string>());
        foreach (var user in new[] { jobsOnly, child, viewer })
        {
            var seen = (await a.GetAsync($"jobs/{jobA}", user)).Body!;
            Assert.Null(seen["workflowRunId"]);
            Assert.DoesNotContain(runA.Id.ToString(), Text(seen), StringComparison.Ordinal);
        }

        Assert.Equal(runB.Id.ToString(), (await a.GetAsync($"jobs/{jobB}", child)).Body!["workflowRunId"]!.GetValue<string>());
        Assert.Null((await a.GetAsync($"jobs/{jobB}", jobsOnly)).Body!["workflowRunId"]);

        // Feeds: jobs, workers, events and audit carry no run, no business ID and no value to a caller without the workflow grant on that queue.
        string[] secrets = [runA.Id.ToString(), runB.Id.ToString(), runA.BusinessId, runB.BusinessId, "ch-7"];
        foreach (var user in new[] { jobsOnly, child, viewer })
        {
            foreach (var path in new[] { "jobs?limit=100", "workers", "events", "audit", "queues", "jobtypes", "settings" })
            {
                var r = await a.GetAsync(path, user);
                if (r.Status == HttpStatusCode.Forbidden)
                {
                    continue; // the viewer has no audit or event grant: refused, which is the point
                }

                Assert.Equal(HttpStatusCode.OK, r.Status);
                foreach (var secret in secrets)
                {
                    if (user == child && secret == runB.Id.ToString())
                    {
                        continue; // the child's own Workflows.Read covers run B's queue
                    }

                    Assert.DoesNotContain(secret, Text(r.Body), StringComparison.Ordinal);
                }
            }
        }

        // Events carry no queue, so a queue-scoped Jobs.Read is refused them; the audit shows run A's reveal to a caller who may read run A.
        Assert.Equal(HttpStatusCode.Forbidden, (await a.GetAsync("events", Users.Scoped)).Status);
        Assert.Contains(runA.Id.ToString(), Text((await a.GetAsync("audit", admin)).Body), StringComparison.Ordinal);
    }
}
