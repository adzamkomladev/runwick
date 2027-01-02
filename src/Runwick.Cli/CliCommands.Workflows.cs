using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Runwick.Management;
using V = Runwick.Cli.CliValueType;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.Cli;

// API bodies as the server writes them (24 §17.5), for describe's result schemas.
internal sealed record WorkflowTypesBody(IReadOnlyList<WorkflowTypeSummary> Items);

internal sealed record WorkflowBulkBody(IReadOnlyList<WorkflowBulkResult> Items, Guid CommandId);

/// <summary>
/// <c>runwick workflows …</c> (24 §17.5, 19 §7): one command per workflow route. Inputs, results and signal payloads come from a file
/// or stdin, never argv; destructive commands need <c>--confirm</c>; commands carry an expected revision (read first outside --agent).
/// </summary>
internal static partial class CliCommands
{
    // A method, not static fields: All (in the other part) is built from it, and static field order across parts is not defined.
    static IEnumerable<CliCommand> WorkflowCommands()
    {
        var id = Arg("id", V.Uuid, "Workflow run ID.");
        var step = Arg("step", V.String, "Step ID (from workflows steps).");
        var generation = Opt("--expected-generation", V.Integer, "Generation last observed; read when absent (not with --agent).", agent: true);
        var confirm = Opt("--confirm", V.Flag, "Required: confirms the previewed effect (see workflows preview / rerun-preview).", required: true);
        var businessId = Opt("--business-id", V.String, "Business ID of the new run (unique per workflow name); derived from the command ID when absent.");
        var input = Opt("--input", V.String, "Workflow input JSON: @file or - (stdin); never inline.", required: true);
        HumanColumn[] runs = Cols("runId", "name", "version", "queue", "state", "revision", "generation", "createdAt");
        var attr = Opt("--attr", V.String, "Attribute filter name=value; give it twice for two (a run must carry both). Sent in a POST body, never the URL.")
            with { Repeatable = true };
        // With --attr a read goes to the route's POST form (workflows:list, :stats, :compare) with the same query and the filter in the body.
        string Route(CliInvocation inv, string get, string post) => inv.Opt("--attr") is null ? get : post;

        yield return Read("workflows types", "List registered and stored workflow types with run counts and the actions each supports.", P.WorkflowsRead,
            typeof(WorkflowTypesBody), _ => "workflowtypes", columns: Cols("name", "version", "queue", "registered", "activeRuns", "runs"));
        yield return Read("workflows list", "List workflow runs, newest first.", P.WorkflowsRead, typeof(ManagementPage<WorkflowSummary>),
            inv => Route(inv, "workflows", "workflows:list") + Q(inv, ("queue", "--queue"), ("name", "--name"), ("version", "--version"), ("state", "--state"),
                ("waitKind", "--wait-kind"), ("attentionCode", "--attention-code"), ("from", "--from"), ("to", "--to")),
            options: [Opt("--queue", V.String, "Queue."), Opt("--name", V.String, "Workflow name."), Opt("--version", V.Integer, "Workflow version."),
                Opt("--state", V.String, "Run state.", allowed: ["ready", "running", "waiting", "needs_attention", "completed", "failed", "cancelled", "timed_out", "continued"]),
                Opt("--wait-kind", V.String, "Runs with an open wait of this kind."), Opt("--attention-code", V.String, "Error code of runs needing attention."),
                Opt("--from", V.Instant, "Created from."), Opt("--to", V.Instant, "Created until."), attr],
            columns: runs, list: true, body: AttributeBody);
        yield return Read("workflows stats", "Count runs by name, version, queue, state and attention code, with the oldest's age.", P.WorkflowsRead,
            typeof(WorkflowStats), inv => Route(inv, "workflows/stats", "workflows:stats")
                + Q(inv, ("queue", "--queue"), ("name", "--name"), ("version", "--version"), ("from", "--from"), ("to", "--to")),
            options: [Opt("--queue", V.String, "Queue."), Opt("--name", V.String, "Workflow name."), Opt("--version", V.Integer, "Workflow version."),
                Opt("--from", V.Instant, "Created from."), Opt("--to", V.Instant, "Created until."), attr], body: AttributeBody);
        yield return Read("workflows compare", "Compare two versions or time windows of one workflow: counts, outcomes, durations and deltas.", P.WorkflowsRead,
            typeof(WorkflowComparison), inv => Route(inv, "workflows/compare", "workflows:compare") + Q(inv, ("name", "--name"), ("queue", "--queue"), ("state", "--state"),
                ("aVersion", "--a-version"), ("aFrom", "--a-from"), ("aTo", "--a-to"), ("bVersion", "--b-version"), ("bFrom", "--b-from"), ("bTo", "--b-to")),
            options: [Opt("--name", V.String, "Workflow name.", required: true), Opt("--queue", V.String, "Queue."), Opt("--state", V.String, "Run state."),
                Opt("--a-version", V.Integer, "Side A version."), Opt("--a-from", V.Instant, "Side A created from."), Opt("--a-to", V.Instant, "Side A created until."),
                Opt("--b-version", V.Integer, "Side B version."), Opt("--b-from", V.Instant, "Side B created from."), Opt("--b-to", V.Instant, "Side B created until."), attr],
            body: AttributeBody);
        yield return Read("workflows get", "Show a run: position, waits, lineage and the actions allowed now (no input, result or error text).", P.WorkflowsRead,
            typeof(WorkflowDetail), inv => "workflows/" + inv.Arg("id"), [id]);
        yield return Read("workflows analyze", "Where a run's time went: active, waiting, back-off and the rest; longest delays first.", P.WorkflowsRead,
            typeof(WorkflowAnalysis), inv => $"workflows/{inv.Arg("id")}/analysis" + (inv.Flag("--baseline") ? "?baseline=true" : ""), [id],
            [Opt("--baseline", V.Flag, "Add the median duration of completed runs of the same version.")]);
        yield return new CliCommand("workflows steps", "List a run's steps, or show one step's attempts and superseded records with --step.", [id],
            [Opt("--step", V.String, "Show this step instead of the list."), LimitOption, CursorOption], false, false, P.WorkflowsRead,
            typeof(ManagementPage<WorkflowStepSummary>), Cols("stepId", "ordinal", "name", "state", "attempts", "generation"),
            (inv, ct) => inv.Opt("--step") is { } s
                ? GetAsync(inv, $"workflows/{inv.Arg("id")}/steps/{Uri.EscapeDataString(s)}", ct)
                : ListAsync(inv, $"workflows/{inv.Arg("id")}/steps", ct));
        yield return Read("workflows history", "List the operator commands applied to a run.", P.WorkflowsRead, typeof(ManagementPage<WorkflowHistoryEntry>),
            inv => $"workflows/{inv.Arg("id")}/history", [id], columns: Cols("commandId", "operation", "actorSubject", "resultingRevision", "effect", "occurredAt"),
            list: true);
        yield return Read("workflows rerun-preview", "Show what a rerun from a step keeps, invalidates and needs afresh, and what blocks it.", P.WorkflowsRerun,
            typeof(WorkflowRerunPreview), inv => $"workflows/{inv.Arg("id")}/steps/{Uri.EscapeDataString(inv.Arg("step"))}/rerun-preview", [id, step]);
        yield return new CliCommand("workflows lookup", "Find runs by name and business ID, or by attributes; the filter is a JSON body (@file or -).", [],
            [Opt("--filter", V.String, "{\"name\",\"businessId\"} or {\"attributes\":{...}}: @file or - (stdin).", required: true)], false, false, P.WorkflowsRead,
            typeof(ManagementPage<WorkflowSummary>), runs, async (inv, ct) => await PostReadAsync(inv, "workflows:lookup", await JsonFrom(inv, "--filter", ct) as JsonObject
                ?? throw CliErrors.Usage("--filter must be a JSON object."), ct));
        yield return new CliCommand("workflows preview", "Read-only impact check of fork, edit-and-rerun, rerun, compensate or bulk (JSON request: @file or -).", [],
            [Opt("--request", V.String, "{\"action\",\"runId\",\"stepId\",\"steps\",\"items\"}: @file or - (stdin).", required: true)], false, false, P.WorkflowsRead,
            typeof(WorkflowPreview), [], async (inv, ct) => await PostReadAsync(inv, "workflows:preview", await JsonFrom(inv, "--request", ct) as JsonObject
                ?? throw CliErrors.Usage("--request must be a JSON object."), ct));

        yield return Mutation("workflows start", "Start a registered workflow from JSON input; a resend with the same command ID reuses the run.", P.WorkflowsStart,
            typeof(WorkflowStartResult), [Arg("name", V.String, "Registered workflow name.")],
            [input, Opt("--version", V.Integer, "Pinned version (default: newest registered)."), businessId],
            async (inv, ct) =>
            {
                CommandId(inv);
                var body = new JsonObject { ["name"] = inv.Arg("name"), ["input"] = await JsonFrom(inv, "--input", ct) };
                Set(body, inv, ("version", "--version"), ("businessId", "--business-id"));
                return await MutateAsync(inv, "workflows:start", body, ct);
            }, runs, reason: false); // a start writes no audit row (24 §17.3), so it takes no reason
        yield return Mutation("workflows signal", "Deliver an event to a run (--run) or to the run bound to --name and --business-id.", P.WorkflowsSignal,
            typeof(WorkflowSignalResult), [],
            [Opt("--run", V.Uuid, "Run ID."), Opt("--name", V.String, "Workflow name (with --business-id)."), Opt("--business-id", V.String, "Business ID (with --name)."),
             Opt("--event", V.String, "Event name.", required: true), Opt("--message-id", V.String, "Message ID (deduplicates delivery).", required: true),
             Opt("--correlation-id", V.String, "Correlation ID when the wait needs one."), Opt("--payload", V.String, "Payload JSON: @file or - (stdin).", required: true)],
            async (inv, ct) =>
            {
                CommandId(inv);
                var body = new JsonObject { ["eventName"] = inv.Opt("--event"), ["messageId"] = inv.Opt("--message-id"), ["payload"] = await JsonFrom(inv, "--payload", ct) };
                Set(body, inv, ("correlationId", "--correlation-id"), ("name", "--name"), ("businessId", "--business-id"));
                return await MutateAsync(inv, inv.Opt("--run") is { } run ? $"workflows/{run}/signal" : "workflows:signal", body, ct);
            });
        yield return RunControl("wake", "End an open sleep early.", P.WorkflowsWake, [id], [Opt("--wait", V.String, "Open sleep's wait ID (from workflows get).", required: true)],
            (inv, b) => b["waitId"] = inv.Opt("--wait"));
        yield return RunControl("pause", "Pause a run (a running body stops at its next checkpoint).", P.WorkflowsPause, [id], [], null);
        yield return RunControl("resume", "Resume a paused run.", P.WorkflowsResume, [id], [], null);
        yield return RunControl("cancel", "Cancel a run (its cleanup runs; a running body gets a cancel request).", P.WorkflowsCancel, [id], [confirm], null);
        yield return RunControl("retry", "Retry a failed step with a fresh budget (same effect key).", P.WorkflowsRetry, [id, step], [], null);
        yield return RunControl("supply-result", "Satisfy a failed step with a value bound to its declared type (a reason is required).", P.WorkflowsSupplyResult,
            [id, step], [Opt("--value", V.String, "Result JSON: @file or - (stdin).", required: true)], null);
        yield return RunControl("rerun", "Rerun from a step in a new generation (a reason is required).", P.WorkflowsRerun, [id, step], [confirm], null);
        yield return RunControl("fork", "Start an independent run from a step's checkpoint.", P.WorkflowsFork, [id, step], [confirm, businessId],
            (inv, b) => Set(b, inv, ("businessId", "--business-id")));
        yield return RunControl("edit-and-rerun", "Start a new run from the beginning with replacement input.", P.WorkflowsEditAndRerun, [id], [confirm, input, businessId],
            (inv, b) => Set(b, inv, ("businessId", "--business-id")));
        yield return RunControl("compensate", "Run registered undo operations for succeeded steps, newest first (a reason is required).", P.WorkflowsCompensate,
            [id], [confirm, Opt("--steps", V.String, "Comma-separated step IDs (see workflows preview).", required: true)],
            (inv, b) => b["steps"] = new JsonArray([.. inv.Opt("--steps")!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => (JsonNode?)JsonValue.Create(s))]));
        yield return Mutation("workflows bulk", "Pause, resume, cancel or retry up to 100 distinct runs listed as JSON Lines {runId, action, expectedRevision, expectedGeneration?, stepId?}.",
            P.WorkflowsBulk, typeof(WorkflowBulkBody), [], [Opt("--file", V.Path, "JSON Lines file, or - for stdin.", required: true), confirm], WorkflowBulkAsync,
            Cols("runId", "status", "code"));
        yield return Mutation("workflows reveal", "Show a run's input, result, event payload or error text; the server writes an audit row first.", P.WorkflowsReadPayload,
            typeof(RevealedWorkflowValue), [id],
            [Opt("--target", V.String, "What to reveal.", required: true, allowed: ["input", "result", "event", "step", "wait", "error", "cleanup", "compensation"]),
             Opt("--error", V.Flag, "Reveal the error text of a step or wait (Workflows.ReadError) instead of its value."), Opt("--step", V.String, "Step ID."),
             Opt("--wait", V.String, "Wait ID."), Opt("--seq", V.Integer, "Inbox sequence number (event).")],
            (inv, ct) =>
            {
                CommandId(inv);
                var target = inv.Opt("--target")!;
                var error = target is "error" or "cleanup" or "compensation" || inv.Flag("--error");
                var body = new JsonObject { ["target"] = target };
                Set(body, inv, ("stepId", "--step"), ("waitId", "--wait"), ("reason", "--reason"));
                if (inv.Long("--seq") is { } seq)
                {
                    body["seq"] = seq;
                }

                return SendRevealAsync(inv, $"workflows/{inv.Arg("id")}/{(error ? "error" : "payload")}:reveal", body, ct);
            });
    }

    /// <summary>
    /// A command on one run: expected revision and generation from options or (outside --agent) the run as read now; the body gets
    /// <c>acknowledge</c> with --confirm, and the step, value or input the action takes.
    /// </summary>
    static CliCommand RunControl(string action, string summary, string permission, CliArgument[] args, CliOption[] options, Action<CliInvocation, JsonObject>? extra) =>
        Mutation("workflows " + action, summary, permission, typeof(WorkflowCommandResult), args,
            [.. options, Opt("--expected-generation", V.Integer, "Generation last observed; read when absent (not with --agent).", agent: true), ExpectedRevision],
            async (inv, ct) =>
            {
                CommandId(inv);
                var run = inv.Arg("id");
                JsonNode? read = null;
                async Task<JsonNode> Run() => read ??= (await inv.Api().ReadAsync("workflows/" + run, P.WorkflowsRead, ct))["run"]!;
                var generation = await ExpectedAsync(inv, "--expected-generation", async () => (await Run())["generation"]!.GetValue<long>());
                var revision = await ExpectedAsync(inv, "--expected-revision", async () => (await Run())["revision"]!.GetValue<long>());
                var body = new JsonObject { ["expectedRevision"] = revision, ["expectedGeneration"] = generation, ["acknowledge"] = inv.Flag("--confirm") };
                if (action == "supply-result")
                {
                    body["value"] = await JsonFrom(inv, "--value", ct);
                }
                else if (action == "edit-and-rerun")
                {
                    body["input"] = await JsonFrom(inv, "--input", ct);
                }

                extra?.Invoke(inv, body);
                var path = args.Length > 1 ? $"workflows/{run}/steps/{Uri.EscapeDataString(inv.Arg("step"))}/{action}" : $"workflows/{run}/{action}";
                return await MutateAsync(inv, path, body, ct);
            });

    static void Set(JsonObject body, CliInvocation inv, params (string Field, string Option)[] map)
    {
        foreach (var (field, option) in map)
        {
            if (inv.Opt(option) is { } value)
            {
                body[field] = option == "--version" ? long.Parse(value, CultureInfo.InvariantCulture) : value;
            }
        }
    }

    /// <summary>JSON from <c>@file</c> or <c>-</c> (stdin): sensitive values never travel in argv (19 §7).</summary>
    static async Task<JsonNode?> JsonFrom(CliInvocation inv, string option, CancellationToken ct)
    {
        var source = inv.Opt(option)!;
        var text = source == "-" ? await inv.Env.In.ReadToEndAsync(ct)
            : source.StartsWith('@') ? await File.ReadAllTextAsync(source[1..], ct)
            : throw CliErrors.Usage($"{option} takes @file or - (stdin); a value is never given inline.");
        if (Encoding.UTF8.GetByteCount(text) > 256 * 1024)
        {
            throw new CliFailure(CliErrors.Of("payload_too_large", "The JSON exceeds 256 KiB."));
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw CliErrors.Usage($"{option} is not valid JSON.");
        }
    }

    /// <summary>
    /// The <c>--attr name=value</c> filter (one or two, split at the first <c>=</c>) as the body <c>{"attributes":{…}}</c>; null without
    /// one. The server checks the limits (24 §14.4).
    /// </summary>
    static JsonObject? AttributeBody(CliInvocation inv)
    {
        if (inv.Opt("--attr") is not { } given)
        {
            return null;
        }

        var attributes = new JsonObject();
        foreach (var pair in given.Split('\0'))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq < 1 || attributes.ContainsKey(pair[..eq]))
            {
                throw CliErrors.Usage("--attr takes name=value, each name once.");
            }

            attributes[pair[..eq]] = pair[(eq + 1)..];
        }

        return attributes.Count > 2 ? throw CliErrors.Usage("--attr may be given at most twice.") : new JsonObject { ["attributes"] = attributes };
    }

    /// <summary>A read sent as POST (lookup, preview) so its selection stays out of the URL; no command ID.</summary>
    static async Task<CommandOutcome> PostReadAsync(CliInvocation inv, string path, JsonObject body, CancellationToken ct)
    {
        var r = await inv.Api().MutateAsync(path, body, ct);
        return r.Status is >= 200 and < 300 ? CommandOutcome.Ok(r.Body) : CommandOutcome.Fail(ApiClient.ErrorOf(r, inv.Command.Permission), null);
    }

    static async Task<CommandOutcome> WorkflowBulkAsync(CliInvocation inv, CancellationToken ct)
    {
        var id = CommandId(inv);
        var file = inv.Opt("--file")!;
        var text = file == "-" ? await inv.Env.In.ReadToEndAsync(ct) : await File.ReadAllTextAsync(file, ct);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length is 0 or > 100)
        {
            throw CliErrors.Usage("The file must hold 1-100 JSON lines.");
        }

        var items = new JsonArray();
        var seen = new HashSet<Guid>();
        foreach (var line in lines)
        {
            try
            {
                var o = JsonNode.Parse(line)!.AsObject();
                // Dropping a named stop or a misspelled target would turn it into an immediate pause.
                if (o.Any(p => p.Key is not ("runId" or "action" or "expectedRevision" or "expectedGeneration" or "stepId")))
                {
                    throw CliErrors.Usage("Unknown workflow bulk field. Use runId, action, expectedRevision, optional expectedGeneration and stepId. A named stop requires a single workflow pause request.");
                }

                var run = Guid.Parse(Str(o["runId"]), CultureInfo.InvariantCulture);
                var action = Str(o["action"]);
                // Item IDs bind the request and run only. Two actions on the same
                // run would collide after the first command had already applied.
                if (!seen.Add(run))
                {
                    throw CliErrors.Usage("Each workflow run can appear only once in a bulk request.");
                }

                var item = new JsonObject
                {
                    ["runId"] = run.ToString("D"), ["action"] = action, ["commandId"] = BulkItemId(id, run).ToString("D"),
                    ["expectedRevision"] = o["expectedRevision"]!.GetValue<long>(),
                };
                if (o["expectedGeneration"] is { } g)
                {
                    item["expectedGeneration"] = g.GetValue<int>();
                }

                if (o["stepId"] is { } s)
                {
                    item["stepId"] = s.GetValue<string>();
                }

                items.Add((JsonNode)item);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NullReferenceException)
            {
                throw CliErrors.Usage("Each line must be {\"runId\", \"action\", \"expectedRevision\"} with optional expectedGeneration and stepId.");
            }
        }

        return await MutateAsync(inv, "workflows:bulk", new JsonObject { ["items"] = items }, ct);
    }
}
