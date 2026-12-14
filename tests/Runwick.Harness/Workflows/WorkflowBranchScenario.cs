using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Harness.Workflows;

[WorkflowName("test.repair")]
public sealed record RepairWorkflow(string Script) : IWorkflow<string>;

[Compensates("charge")]
internal sealed class RepairHandler : IWorkflowHandler<RepairWorkflow, string>, IWorkflowCompensation<RepairWorkflow>
{
    public Task CompensateAsync(RepairWorkflow input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken) =>
        wf.StepAsync("refund", () => Task.CompletedTask);

    public async Task<string> RunAsync(RepairWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        if (input.Script == "group")
        {
            var both = await wf.WaitForAllAsync("release", [EventSpec.For<string>("approval"), EventSpec.For<int>("webhook")]);
            return both.Value!.Get<string>("approval") + ":" + both.Value.Get<int>("webhook");
        }

        await wf.StepAsync("charge", () => Task.FromResult("ch-1"));
        var quote = await wf.StepAsync<int>("quote", () => throw new PermanentJobFailureException("pricing_down", "No quote."));
        await wf.StepAsync("notify", () => Task.FromException(new PermanentJobFailureException("offline", "Offline.")));
        await wf.SleepAsync("later", TimeSpan.FromDays(1));
        return "quote:" + quote;
    }
}

/// <summary>WF16/28/32–34: drive the same commands through the session and a transport, including lost replies.</summary>
internal static class WorkflowBranchScenario
{
    public static async Task GroupAsync(IManagementSession session, ManagementCaller caller, Func<Guid, Task<JsonNode>> detail,
        Func<Guid, string, Task<JsonNode>> reveal, Func<Guid, WorkflowSignalRequest, bool, Task> signal,
        Func<WorkflowStartRequest, bool, Task<Guid>> start)
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new WorkflowStartRequest(Guid.CreateVersion7(), "test.repair", JsonNode.Parse("""{"script":"group"}"""));
        var run = await start(request, false);
        const string Payload = "private-approval-134";
        async Task Progress(int received)
        {
            await WorkerHost.WaitUntil(() =>
            {
                var d = session.GetWorkflowAsync(caller, run, ct).GetAwaiter().GetResult();
                return d.Run.State == "waiting" && d.OpenWaits.Any(x => x.Kind == "all" && x.Received == received);
            }, TimeSpan.FromSeconds(120), $"group progress {received}/2");
            var page = await detail(run);
            Assert.DoesNotContain(Payload, page.ToJsonString(), StringComparison.Ordinal);
            var waits = page["openWaits"]!.AsArray();
            var group = Assert.Single(waits, w => (string?)w!["kind"] == "all")!;
            Assert.Equal(2, (int)group["members"]!);
            Assert.Equal(received, (int)group["received"]!);
            Assert.Equal(2 - received, waits.Count(w => (string?)w!["kind"] == "member"));
        }

        await Progress(0);
        var waiting = await session.GetWorkflowAsync(caller, run, ct);
        Assert.Equal($"cmd:{request.CommandId:D}", waiting.BusinessId);
        var replay = await session.StartWorkflowAsync(caller, request, ct);
        Assert.Equal((run, "reused", waiting.Run.Revision), (replay.RunId, replay.Disposition, replay.Revision));
        var conflict = await Assert.ThrowsAsync<ManagementConflictException>(() =>
            session.StartWorkflowAsync(caller, request with { Input = JsonNode.Parse("""{"script":"bulk"}""") }, ct));
        Assert.Equal(RunwickErrorCodes.CommandConflict, conflict.Code);
        var member = Assert.Single(waiting.OpenWaits, w => w.Kind == "member" && w.EventName == "approval");
        var approval = new WorkflowSignalRequest("approval", Guid.CreateVersion7().ToString("D"), JsonValue.Create(Payload),
            WaitId: member.WaitId, ExpectedRevision: waiting.Run.Revision);
        await signal(run, approval, false);
        // The binding is now stale. A retry, even after closure, must
        // recognize the original message before inspecting that binding.
        var resend = approval with { Payload = JsonValue.Create("changed") };
        Assert.Equal("duplicate", (await session.SignalWorkflowAsync(caller, run, resend, ct)).Disposition);
        await Progress(1);
        var invalid = await Assert.ThrowsAsync<ManagementValidationException>(() =>
            session.SignalWorkflowAsync(caller, run, new WorkflowSignalRequest("webhook", "m-hook", JsonValue.Create("wrong")), ct));
        Assert.Equal("workflow_signal_type_mismatch", invalid.Code);
        await Progress(1);
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(caller, run, new WorkflowSignalRequest("webhook", "m-hook", JsonValue.Create(7)), ct)).Disposition);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(caller, run, ct).GetAwaiter().GetResult().Run.State == "completed",
            TimeSpan.FromSeconds(120), "both group members received");
        var done = await detail(run);
        Assert.Empty(done["openWaits"]!.AsArray());
        Assert.DoesNotContain(Payload, done.ToJsonString(), StringComparison.Ordinal);

        var original = (await session.GetWorkflowAsync(caller, run, ct)).Run;
        Assert.Equal(run, await start(request, true));
        await signal(run, resend, true);
        Assert.Empty((await session.ListWorkflowHistoryAsync(caller, run, cancellationToken: ct)).Items);
        Assert.Empty((await session.ListAuditAsync(caller, new AuditQuery("workflow", run.ToString("D")), ct)).Items);
        var value = await session.RevealWorkflowAsync(caller, run, false, new WorkflowRevealRequest("result", Reason: "session check"), ct);
        Assert.Equal(Payload + ":7", value.Value!.GetValue<string>());
        var response = await reveal(run, "transport check");
        Assert.Equal(value.RunId, Guid.Parse(response["runId"]!.GetValue<string>()));
        Assert.Equal(value.Target, response["target"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(value.Value, response["value"]));
        var rows = (await session.ListAuditAsync(caller, new AuditQuery("workflow", run.ToString("D")), ct)).Items
            .Where(a => a.Operation == "RevealPayload").OrderBy(a => a.AuditId).ToArray();
        Assert.Equal(["session check", "transport check"], rows.Select(a => a.Reason));
        Assert.Equal([caller.Actor.Subject, "admin"], rows.Select(a => a.ActorSubject));
        Assert.Equal(2, rows.Select(a => a.CommandId).Distinct().Count());
        Assert.All(rows, a =>
        {
            Assert.NotEqual(Guid.Empty, a.CommandId);
            Assert.Equal("result", a.Details["target"]!.GetValue<string>());
            Assert.DoesNotContain(Payload, a.Details.ToJsonString(), StringComparison.Ordinal);
        });
        var after = (await session.GetWorkflowAsync(caller, run, ct)).Run;
        Assert.Equal((original.Generation, original.Revision), (after.Generation, after.Revision));
        Assert.DoesNotContain(Payload, (await detail(run)).ToJsonString(), StringComparison.Ordinal);
    }

    static void CheckDecision(IReadOnlyList<AuditEntry> audit, WorkflowHistoryEntry entry, WorkflowControlRequest request, string actor)
    {
        var row = Assert.Single(audit, a => a.CommandId == request.CommandId);
        Assert.Equal(request.CommandId, entry.CommandId);
        Assert.Equal(actor, entry.ActorSubject);
        Assert.Equal(request.ExpectedRevision, entry.ExpectedRevision);
        // A control can also transition the run to ready. The audit and
        // history must agree on the final revision of the whole decision.
        Assert.True(entry.ResultingRevision > request.ExpectedRevision);
        Assert.Equal(entry.Operation, row.Operation);
        Assert.Equal(entry.ActorSubject, row.ActorSubject);
        Assert.Equal(request.Reason, row.Reason);
        Assert.Equal(entry.ExpectedRevision, row.ExpectedRevision);
        Assert.Equal(entry.ResultingRevision, row.ResultingRevision);
        Assert.Equal(entry.Effect, row.Details["effect"]?.GetValue<string>());
        Assert.Equal(entry.NewRunId?.ToString("D"), row.Details["newRunId"]?.GetValue<string>());
    }

    public static async Task RepairAsync(DriverFixture f, IManagementSession session, ManagementCaller caller,
        Func<Guid, string, WorkflowControlRequest, bool, Task> send)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var transport in new[] { false, true })
        {
            var run = (await session.StartWorkflowAsync(caller,
                new WorkflowStartRequest(Guid.CreateVersion7(), "test.repair", JsonNode.Parse("""{"script":"repair"}""")), ct)).RunId;
            Task<WorkflowDetail> Read() => session.GetWorkflowAsync(caller, run, ct);
            async Task<WorkflowDetail> After(string state, long revision)
            {
                await WorkerHost.WaitUntil(() =>
                {
                    var head = Read().GetAwaiter().GetResult().Run;
                    return head.Revision > revision && head.State == state;
                }, TimeSpan.FromSeconds(120), $"run {run} {state} after {revision}");
                return await Read();
            }

            async Task<string> Failed(string name)
            {
                var steps = (await session.ListWorkflowStepsAsync(caller, run, cancellationToken: ct)).Items;
                return Assert.Single(steps, s => s.Name == name && s.State == "failed").StepId;
            }

            async Task Submit(string action, WorkflowControlRequest request, bool replay)
            {
                if (transport)
                {
                    await send(run, action, request, replay);
                    return;
                }

                var result = await session.ControlWorkflowAsync(caller, run, action, request, ct);
                Assert.True(result.Succeeded, result.Code);
                Assert.Equal(replay, result.Replayed);
            }

            var current = await After("needs_attention", 0);
            var quote = await Failed("quote");
            var commands = new List<WorkflowControlRequest>();
            async Task<WorkflowControlRequest> Apply(string action, string next, string? step = null, JsonNode? value = null)
            {
                var command = new WorkflowControlRequest(Guid.CreateVersion7(), current.Run.Revision, current.Run.Generation, "repair drill")
                {
                    StepId = step, WaitId = action == "wake" ? Assert.Single(current.OpenWaits).WaitId : null,
                    Value = value, Acknowledge = action == "rerun",
                };
                commands.Add(command);
                await Submit(action, command, false);
                current = await After(next, command.ExpectedRevision);
                await Submit(action, command, true);
                return command;
            }

            await Apply("retry", "needs_attention", quote);
            Assert.Equal(quote, await Failed("quote"));
            var supplied = await Apply("supply-result", "needs_attention", quote, JsonValue.Create(42));
            await Apply("supply-result", "waiting", await Failed("notify"));
            await Apply("wake", "completed");
            var result = await session.RevealWorkflowAsync(caller, run, false, new WorkflowRevealRequest("result", Reason: "repair check"), ct);
            Assert.Equal("quote:42", result.Value!.GetValue<string>());
            await Apply("rerun", "needs_attention", quote);
            Assert.Equal(2, current.Run.Generation);
            await Submit("supply-result", supplied, true);
            Assert.Equal(quote, await Failed("quote"));

            // The charge before the cut still belongs to this run. Compensate
            // it exactly once, preserving generation 2's failed quote.
            Task<WorkflowPreview> Preview() => session.PreviewWorkflowAsync(caller, new WorkflowPreviewRequest("compensate", run), ct);
            var charge = Assert.Single((await Preview()).Compensation!);
            var undo = new WorkflowControlRequest(Guid.CreateVersion7(), current.Run.Revision, current.Run.Generation, "refund")
            {
                Steps = [charge], Acknowledge = true,
            };
            commands.Add(undo);
            await Submit("compensate", undo, false);
            await WorkerHost.WaitUntil(() => Read().GetAwaiter().GetResult().Run.CompensationState == "completed",
                TimeSpan.FromSeconds(120), "refund completed");
            await Submit("compensate", undo, true);
            Assert.Empty((await Preview()).Compensation!);
            Assert.Equal("needs_attention", (await Read()).Run.State);
            Assert.Equal(quote, await Failed("quote"));
            var steps = (await session.ListWorkflowStepsAsync(caller, run, cancellationToken: ct)).Items;
            Assert.Single(steps, s => s.Kind == "undo" && s.Name == "refund" && s.Attempts == 1);
            Assert.Single(steps, s => s.Kind == "undone" && s.Name == charge);
            var history = (await session.ListWorkflowHistoryAsync(caller, run, cancellationToken: ct)).Items.OrderBy(h => h.ResultingRevision).ToList();
            Assert.Equal(commands.Select(c => c.CommandId), history.Select(h => h.CommandId));
            Assert.Equal([1, 1, 1, 1, 2, 2], history.Select(h => h.Generation));
            Assert.Equal(["WorkflowRetryStep", "WorkflowSupplyResult", "WorkflowSupplyResult", "WorkflowWake", "WorkflowRerun", "WorkflowCompensate"],
                history.Select(h => h.Operation));
            Assert.Equal(["retrying", "result_supplied", "result_supplied", "woken", "rerun", "compensation_requested"], history.Select(h => h.Effect));
            var audit = (await session.ListAuditAsync(caller, new AuditQuery("workflow", run.ToString("D")), ct)).Items;
            foreach (var (request, entry) in commands.Zip(history))
            {
                CheckDecision(audit, entry, request, transport ? "admin" : caller.Actor.Subject);
            }

            foreach (var (operation, expected) in new[] { ("WorkflowRetryStep", 1), ("WorkflowSupplyResult", 2), ("WorkflowWake", 1),
                ("WorkflowRerun", 1), ("WorkflowCompensate", 1) })
            {
                Assert.Equal(expected, await f.CountAsync("""
                    SELECT count(*) FROM runwick.management_audit WHERE operation = @o AND target_kind = 'workflow' AND target_id = @t
                    """, ("o", operation), ("t", run.ToString("D"))));
            }
        }
    }

    public static async Task BulkAsync(DriverFixture f, IManagementSession session, ManagementCaller caller,
        Func<Guid, WorkflowBulkTarget[], Task<JsonArray>> send)
    {
        await BulkScenarioAsync(f, session, caller, caller.Actor.Subject, async (_, items) =>
        {
            var results = await session.BulkWorkflowsAsync(caller, items, "bulk drill", TestContext.Current.CancellationToken);
            return new JsonArray(results.Select(r => new JsonObject
            {
                ["runId"] = r.RunId.ToString("D"), ["status"] = r.Status, ["code"] = r.Code,
            }).ToArray());
        });
        await BulkScenarioAsync(f, session, caller, "admin", send);
    }

    static async Task BulkScenarioAsync(DriverFixture f, IManagementSession session, ManagementCaller caller, string actor,
        Func<Guid, WorkflowBulkTarget[], Task<JsonArray>> send)
    {
        var ct = TestContext.Current.CancellationToken;
        Task<WorkflowDetail> Read(Guid id) => session.GetWorkflowAsync(caller, id, ct);
        async Task<WorkflowSummary> Start()
        {
            var id = (await session.StartWorkflowAsync(caller,
                new WorkflowStartRequest(Guid.CreateVersion7(), "test.repair", JsonNode.Parse("""{"script":"bulk"}""")), ct)).RunId;
            await WorkerHost.WaitUntil(() => Read(id).GetAwaiter().GetResult().Run.State == "needs_attention",
                TimeSpan.FromSeconds(120), "bulk target failed quote");
            return (await Read(id)).Run;
        }

        // Use the CLI's public item-ID contract (19 §5.4) on all four
        // surfaces. In particular a retry must not depend on file position.
        static WorkflowBulkTarget Item(Guid batch, WorkflowSummary run, string action, string? step = null)
        {
            byte[] input = [.. "runwick.cli.bulk.v1\0"u8, .. batch.ToByteArray(true), .. run.RunId.ToByteArray(true)];
            var digest = System.Security.Cryptography.SHA256.HashData(input);
            digest[6] = (byte)(0x80 | (digest[6] & 15));
            digest[8] = (byte)(0x80 | (digest[8] & 63));
            return new(run.RunId, action, new Guid(digest.AsSpan(0, 16), bigEndian: true), run.Revision, run.Generation, step);
        }

        var pause = await Start();
        var cancel = await Start();
        var retry = await Start();
        var step = Assert.Single((await session.ListWorkflowStepsAsync(caller, retry.RunId, cancellationToken: ct)).Items,
            s => s.Name == "quote").StepId;
        var stale = await Start();
        var batch = Guid.CreateVersion7();
        WorkflowBulkTarget[] targets = [Item(batch, pause, "pause"), Item(batch, stale, "cancel") with { ExpectedRevision = stale.Revision - 1 },
            Item(batch, retry, "retry", step), Item(batch, cancel, "cancel")];
        var late = await Start();
        async Task Check(Guid id, WorkflowBulkTarget[] items, params string[] statuses)
        {
            var rows = await send(id, items);
            Assert.Equal(items.Select(i => i.RunId), rows.Select(r => Guid.Parse(r!["runId"]!.GetValue<string>())));
            Assert.Equal(statuses, rows.Select(r => r!["status"]!.GetValue<string>()));
            if (items.Length > 1)
            {
                Assert.Equal("stale_revision", rows[1]!["code"]!.GetValue<string>());
            }
        }

        // Simulate interruption after the first command, then lose the full reply.
        await Check(batch, [targets[0]], "applied");
        await Check(batch, targets, "applied", "rejected", "applied", "applied");
        await WorkerHost.WaitUntil(() => Read(cancel.RunId).GetAwaiter().GetResult().Run.State == "cancelled"
            && Read(retry.RunId).GetAwaiter().GetResult().Run.State == "needs_attention",
            TimeSpan.FromSeconds(120), "bulk cancellation and retried quote");
        await Check(batch, targets, "applied", "rejected", "applied", "applied");
        var paused = (await Read(pause.RunId)).Run;
        Assert.True(paused.Paused);
        var resume = Guid.CreateVersion7();
        WorkflowBulkTarget[] resumeItems = [Item(resume, paused, "resume")];
        await Check(resume, resumeItems, "applied");
        await Check(resume, resumeItems, "applied");
        Assert.False((await Read(pause.RunId)).Run.Paused);
        foreach (var (run, operations) in new (Guid, string[])[]
        {
            (pause.RunId, ["WorkflowPause", "WorkflowResume"]), (retry.RunId, ["WorkflowRetryStep"]),
            (cancel.RunId, ["WorkflowCancel"]), (stale.RunId, []), (late.RunId, []),
        })
        {
            var history = (await session.ListWorkflowHistoryAsync(caller, run, cancellationToken: ct)).Items.OrderBy(h => h.ResultingRevision).ToList();
            Assert.Equal(operations, history.Select(h => h.Operation));
            var audit = (await session.ListAuditAsync(caller, new AuditQuery("workflow", run.ToString("D")), ct)).Items;
            var commands = targets.Concat(resumeItems).Where(i => i.RunId == run && run != stale.RunId).ToList();
            Assert.Equal(commands.Select(i => i.CommandId), history.Select(h => h.CommandId));
            foreach (var (item, entry) in commands.Zip(history))
            {
                Assert.Equal(item.ExpectedGeneration, entry.Generation);
                CheckDecision(audit, entry, new WorkflowControlRequest(item.CommandId, item.ExpectedRevision, item.ExpectedGeneration, "bulk drill"), actor);
            }
            Assert.Equal(operations.LongLength, await f.CountAsync("""
                SELECT count(*) FROM runwick.management_audit WHERE target_kind = 'workflow' AND target_id = @t
                  AND operation IN ('WorkflowPause','WorkflowResume','WorkflowCancel','WorkflowRetryStep')
                """, ("t", run.ToString("D"))));
        }
    }

    public static async Task CheckAsync(DriverFixture f, IManagementSession session, ManagementCaller caller, string workflow,
        string original, string replacement, Func<Guid, string, WorkflowControlRequest, Task<(Guid? Created, string? Code)>> send)
    {
        var ct = TestContext.Current.CancellationToken;
        Task<WorkflowDetail> Read(Guid id) => session.GetWorkflowAsync(caller, id, ct);
        Task Waiting(Guid id) => WorkerHost.WaitUntil(() => Read(id).GetAwaiter().GetResult().Run.State == "waiting",
            TimeSpan.FromSeconds(120), $"branch scenario {id} waiting");
        async Task<string> Charge(Guid id)
        {
            var saved = Assert.Single((await session.ListWorkflowStepsAsync(caller, id, cancellationToken: ct)).Items);
            var value = await session.RevealWorkflowAsync(caller, id, false, new WorkflowRevealRequest("step", saved.StepId, Reason: "branch check"), ct);
            return value.Value!.GetValue<string>();
        }

        foreach (var transport in new[] { false, true })
        {
            var source = (await session.StartWorkflowAsync(caller,
                new WorkflowStartRequest(Guid.CreateVersion7(), workflow, JsonNode.Parse(original)), ct)).RunId;
            await Waiting(source);
            var step = Assert.Single((await session.ListWorkflowStepsAsync(caller, source, cancellationToken: ct)).Items);
            var copies = new HashSet<Guid>();
            foreach (var edit in new[] { false, true })
            {
                var action = edit ? "edit-and-rerun" : "fork";
                var operation = edit ? "WorkflowEditAndRerun" : "WorkflowFork";
                var detail = await Read(source);
                var before = detail.Run;
                var request = new WorkflowControlRequest(Guid.CreateVersion7(), before.Revision, before.Generation, "branch drill")
                {
                    StepId = edit ? null : step.StepId, Acknowledge = true, BusinessId = Guid.NewGuid().ToString("N"),
                    Input = edit ? JsonNode.Parse(replacement) : null,
                };
                async Task<(Guid? Created, string? Code)> Submit(WorkflowControlRequest command, bool replay = false)
                {
                    if (transport)
                    {
                        return await send(source, action, command);
                    }

                    try
                    {
                        var result = await session.ControlWorkflowAsync(caller, source, action, command, ct);
                        Assert.Equal(replay, result.Replayed);
                        Assert.Equal(result.Succeeded, result.NewRunId.HasValue);
                        return (result.NewRunId, result.Code);
                    }
                    catch (ManagementValidationException ex)
                    {
                        return (null, ex.Code);
                    }
                }

                if (edit)
                {
                    var invalid = await Submit(request with { Input = JsonNode.Parse("""["invalid-order"]""") });
                    Assert.Null(invalid.Created);
                    Assert.Equal("invalid_input", invalid.Code);
                    var conflict = await Submit(request with { CommandId = Guid.CreateVersion7(), BusinessId = detail.BusinessId });
                    Assert.Null(conflict.Created);
                    Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);
                    Assert.Equal(before.Revision, (await Read(source)).Run.Revision);
                    Assert.Equal(copies.Count, (await session.ListWorkflowHistoryAsync(caller, source, cancellationToken: ct)).Items.Count);
                }

                var accepted = await Submit(request);
                Assert.Null(accepted.Code);
                var created = accepted.Created!.Value;
                Assert.NotEqual(source, created);
                Assert.True(copies.Add(created));
                await Waiting(created);
                Assert.Equal(accepted, await Submit(request, replay: true));
                var branch = await Read(created);
                Assert.Equal(request.BusinessId, branch.BusinessId);
                Assert.Equal(source, branch.Lineage.SourceRunId);
                Assert.Equal(edit ? "edit" : "fork", branch.Lineage.SourceKind);
                Assert.Equal(request.StepId, branch.Lineage.SourceStepId);
                Assert.Equal(edit ? "ch-2" : "ch-1", await Charge(created));
                Assert.Equal("ch-1", await Charge(source));
                var history = (await session.ListWorkflowHistoryAsync(caller, source, cancellationToken: ct)).Items;
                Assert.Equal(copies.Count, history.Count);
                var entry = Assert.Single(history, h => h.CommandId == request.CommandId);
                Assert.Equal(operation, entry.Operation);
                Assert.Equal(created, entry.NewRunId);
                Assert.Equal(edit ? "edited" : "forked", entry.Effect);
                Assert.Equal(before.Generation, entry.Generation);
                var audit = (await session.ListAuditAsync(caller, new AuditQuery("workflow", source.ToString("D")), ct)).Items;
                CheckDecision(audit, entry, request, transport ? "admin" : caller.Actor.Subject);
                Assert.Equal(1, await f.CountAsync("""
                    SELECT count(*) FROM runwick.management_audit WHERE operation = @o AND target_kind = 'workflow' AND target_id = @t
                    """, ("o", operation), ("t", source.ToString("D"))));
                Assert.Equal("waiting", (await Read(source)).Run.State);
            }
        }
    }
}
