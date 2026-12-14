using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Harness.Workflows;

[WorkflowName("test.repair")]
public sealed record RepairWorkflow(string Script) : IWorkflow<string>;

internal sealed class RepairHandler : IWorkflowHandler<RepairWorkflow, string>
{
    public Task<string> RunAsync(RepairWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken) => RepairAsync(wf);

    internal static async Task<string> RepairAsync(IWorkflowContext wf)
    {
        var quote = await wf.StepAsync<int>("quote", () => throw new PermanentJobFailureException("pricing_down", "No quote."));
        await wf.StepAsync("notify", () => Task.FromException(new PermanentJobFailureException("offline", "Offline.")));
        await wf.SleepAsync("later", TimeSpan.FromDays(1));
        return "quote:" + quote;
    }
}

/// <summary>WF16/32/33: run the same branch commands through the session and a transport, including a lost reply.</summary>
internal static class WorkflowBranchScenario
{
    public static async Task RepairAsync(DriverFixture f, IManagementSession session, ManagementCaller caller, string workflow,
        Func<Guid, string, WorkflowControlRequest, bool, Task> send)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var transport in new[] { false, true })
        {
            var run = (await session.StartWorkflowAsync(caller,
                new WorkflowStartRequest(Guid.CreateVersion7(), workflow, JsonNode.Parse("""{"script":"repair"}""")), ct)).RunId;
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
            var commands = new List<Guid>();
            async Task<WorkflowControlRequest> Apply(string action, string next, string? step = null, JsonNode? value = null)
            {
                var command = new WorkflowControlRequest(Guid.CreateVersion7(), current.Run.Revision, current.Run.Generation, "repair drill")
                {
                    StepId = step, WaitId = action == "wake" ? Assert.Single(current.OpenWaits).WaitId : null,
                    Value = value, Acknowledge = action == "rerun",
                };
                commands.Add(command.CommandId);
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
            var history = (await session.ListWorkflowHistoryAsync(caller, run, cancellationToken: ct)).Items.OrderBy(h => h.ResultingRevision).ToList();
            Assert.Equal(commands, history.Select(h => h.CommandId));
            Assert.Equal(["retrying", "result_supplied", "result_supplied", "woken", "rerun"], history.Select(h => h.Effect));
            foreach (var (operation, expected) in new[] { ("WorkflowRetryStep", 1), ("WorkflowSupplyResult", 2), ("WorkflowWake", 1), ("WorkflowRerun", 1) })
            {
                Assert.Equal(expected, await f.CountAsync("""
                    SELECT count(*) FROM runwick.management_audit WHERE operation = @o AND target_kind = 'workflow' AND target_id = @t
                    """, ("o", operation), ("t", run.ToString("D"))));
            }
        }
    }

    public static async Task CheckAsync(DriverFixture f, IManagementSession session, ManagementCaller caller, string workflow,
        string original, string replacement, Func<Guid, string, WorkflowControlRequest, Task<Guid>> send)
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
                var before = (await Read(source)).Run;
                var request = new WorkflowControlRequest(Guid.CreateVersion7(), before.Revision, before.Generation, "branch drill")
                {
                    StepId = edit ? null : step.StepId, Acknowledge = true, BusinessId = Guid.NewGuid().ToString("N"),
                    Input = edit ? JsonNode.Parse(replacement) : null,
                };
                async Task<Guid> Submit(bool replay)
                {
                    if (transport)
                    {
                        return await send(source, action, request);
                    }

                    var result = await session.ControlWorkflowAsync(caller, source, action, request, ct);
                    Assert.True(result.Succeeded, result.Code);
                    Assert.Equal(replay, result.Replayed);
                    return result.NewRunId!.Value;
                }

                var created = await Submit(false);
                Assert.NotEqual(source, created);
                Assert.True(copies.Add(created));
                await Waiting(created);
                Assert.Equal(created, await Submit(true));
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
                Assert.Equal(before.Revision, entry.ExpectedRevision);
                Assert.Equal(1, await f.CountAsync("""
                    SELECT count(*) FROM runwick.management_audit WHERE operation = @o AND target_kind = 'workflow' AND target_id = @t
                    """, ("o", operation), ("t", source.ToString("D"))));
                Assert.Equal("waiting", (await Read(source)).Run.State);
            }
        }
    }
}
