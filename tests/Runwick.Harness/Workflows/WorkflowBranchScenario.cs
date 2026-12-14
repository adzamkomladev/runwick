using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;

namespace Runwick.Harness.Workflows;

/// <summary>WF16/32/33: run the same branch commands through the session and a transport, including a lost reply.</summary>
internal static class WorkflowBranchScenario
{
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
