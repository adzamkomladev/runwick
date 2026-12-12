using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Runwick.Harness.Workflows;
using Runwick.Protocol;

namespace Runwick.Harness.Peer;

/// <summary>
/// <c>startWorkflowWorker</c> (WF05, recovery drill): hosts the drill workflow (<see cref="DrillOrder"/>) with one execution slot in this
/// process. <c>dir</c> is the fake service's directory; <c>killAt</c> a handler point where this process reports <c>atBarrier</c> and
/// stops for good. Store points are armed with <c>armFault</c> (operation <c>wf.SaveStep</c>, <c>wf.Finish</c>..., action KillProcess).
/// </summary>
internal static class PeerWorkflows
{
    static WorkerHost? _host;

    public static async Task<JsonObject> StartAsync(JsonObject m, IFaultInjector faults, PeerOutput output)
    {
        if (_host is not null)
        {
            throw new InvalidOperationException("workflow worker already started");
        }

        var options = new DrillOptions
        {
            Directory = m["dir"]!.GetValue<string>(),
            KillAt = m["killAt"]?.GetValue<string>(),
            Report = point => output.Write(new JsonObject { ["type"] = "atBarrier", ["point"] = point, ["action"] = "KillProcess" }),
        };
        _host = DrillHosts.Create(m["cs"]!.GetValue<string>(), m["app"]!.GetValue<string>(), faults, options);
        await _host.StartAsync().ConfigureAwait(false);
        return new JsonObject { ["workerInstanceId"] = _host.Engine.WorkerInstanceId.ToString("D") };
    }
}
