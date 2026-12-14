using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Serialization;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Contract.Tests;

/// <summary>
/// WF01 workflow wire vectors (tests/vectors/wire/workflow.json, written by the independent Node encoder from spec 24): the C# digests
/// reproduce them byte for byte, and on every store a run started with the vector input stores that input, step identities and start
/// fingerprint, and replays its saved step and wait digests after a reload.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowVectorContractTests
{
    public static TheoryData<StoreKind> Kinds => CoreContractTests.Kinds;

    static readonly Lazy<JsonElement> Vectors = new(() =>
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests", "vectors", "wire", "workflow.json");
            if (File.Exists(Path.Combine(dir.FullName, "Runwick.slnx")))
            {
                return JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
            }
        }

        throw new InvalidOperationException("Runwick.slnx not found above " + AppContext.BaseDirectory);
    });

    static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    static string? N(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();

    static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    static CanonicalValue Part(JsonElement p) =>
        p.TryGetProperty("str", out var s) ? CanonicalValue.Str(s.GetString()!)
        : p.TryGetProperty("int", out var i) ? CanonicalValue.Int(i.GetInt64())
        : p.GetProperty("obj").EnumerateObject().Aggregate(CanonicalValue.Object(), (o, x) => o.Add(x.Name, x.Value.GetInt64())).Build();

    [Fact]
    [Trait("Case", "WF01")]
    public void The_workflow_digests_reproduce_the_vectors()
    {
        var v = Vectors.Value;
        foreach (var c in v.GetProperty("capabilities").EnumerateArray())
        {
            Assert.Equal(c.GetProperty("capability").GetInt32(), WorkflowValues.Capability(S(c, "name"), c.GetProperty("version").GetInt32()));
        }

        foreach (var c in v.GetProperty("steps").EnumerateArray())
        {
            var (kind, name, key, occurrence) = (S(c, "kind"), S(c, "name"), N(c, "key"), c.GetProperty("occurrence").GetInt32());
            Assert.Equal(S(c, "id"), WorkflowValues.Id(kind, name, key, occurrence));
            Assert.Equal(S(c, "stepDigest"), Hex(WorkflowValues.StepDigest(kind, name, key, occurrence, S(c, "resultType"))));
        }

        foreach (var c in v.GetProperty("waits").EnumerateArray())
        {
            var parts = c.GetProperty("parts").EnumerateArray().Select(p => (S(p, "category"), Part(p))).ToArray();
            Assert.Equal(S(c, "digest"), Hex(WorkflowValues.WaitDigest(S(c, "kind"), parts)));
        }

        var input = v.GetProperty("input");
        var payload = Encoding.UTF8.GetBytes(S(input, "payload"));
        Assert.Equal(S(input, "canonicalHex"), Hex(CanonicalEncoder.Encode(JsonPayloadScanner.Scan(payload))));
        Assert.Equal(S(input, "inputDigest"), Hex(WorkflowValues.InputDigest(payload)));
        Assert.Equal(S(input, "inputDigest"), Hex(WorkflowValues.InputDigest(Encoding.UTF8.GetBytes(S(input, "reordered")))));
        var reusable = WorkflowValues.StepDigest("step", "charge", null, 0, "System.String", (S(input, "inputType"), Hex(WorkflowValues.InputDigest(payload))));
        Assert.Equal(S(input, "reusableDigest"), Hex(reusable));
        Assert.NotEqual(S(v.GetProperty("steps")[0], "stepDigest"), Hex(reusable));
        foreach (var s in input.GetProperty("starts").EnumerateArray())
        {
            var ticks = s.GetProperty("timeout").GetInt64();
            Assert.Equal(S(s, "startDigest"), Hex(WorkflowValues.StartDigest(payload, s.GetProperty("version").GetInt32(), S(s, "queue"),
                ticks < 0 ? null : TimeSpan.FromTicks(ticks))));
        }

        foreach (var e in v.GetProperty("effects").EnumerateArray())
        {
            Assert.Equal(S(e, "idempotencyKey"), WorkflowValues.IdempotencyKey(S(e, "application"), Guid.Parse(S(e, "run")), S(e, "step"),
                e.GetProperty("generation").GetInt32()));
        }

        // A changed category changes only its own slice (WF27), and the comparison names it.
        var waits = v.GetProperty("waits").EnumerateArray().ToDictionary(w => S(w, "id"), w => Convert.FromHexString(S(w, "digest")));
        Assert.Equal("payload type", WorkflowValues.ChangedCategories(waits["WD-event"], waits["WD-event-type"], "payload type", "timeout"));
        Assert.Equal("timeout", WorkflowValues.ChangedCategories(waits["WD-event"], waits["WD-event-timeout"], "payload type", "timeout"));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF01")]
    public async Task A_run_started_with_the_vector_input_stores_its_digests_and_replays_them_on_every_store(StoreKind kind)
    {
        var v = Vectors.Value;
        await using var f = await DriverFixture.StartAsync("wf_vec_" + Guid.NewGuid().ToString("N")[..8], kind);
        var scripts = new SuiteScripts();
        scripts.Scripts["vector"] = async (_, wf, _) =>
        {
            var first = await wf.StepAsync("charge", () => Task.FromResult("paid:" + scripts.Hit("charge")));
            var keyed = await wf.StepAsync("charge", () => Task.FromResult("keyed:" + scripts.Hit("keyed")), key: "a");
            var go = await wf.WaitForEventAsync<string>("go");
            return $"{first}|{keyed}|{go.Value}";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var input = new SuiteWorkflow("vector", 7, "café");
        var start = await client.StartAsync(input, new WorkflowStartOptions { BusinessId = "wf-vector" });
        await WorkerHost.WaitUntil(() => client.GetAsync(start.RunId).GetAwaiter().GetResult()!.State == "waiting", Long, "waiting");

        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var read = (await store.ReadRunAsync(start.RunId.Value, CancellationToken.None))!;
        var vector = v.GetProperty("input");
        Assert.Equal(S(vector, "inputDigest"), Hex(WorkflowValues.InputDigest(read.Input)));
        var plain = v.GetProperty("input").GetProperty("starts").EnumerateArray().First();
        Assert.Equal(("default", S(plain, "startDigest")), (read.Head.Queue, Hex(WorkflowValues.StartDigest(read.Input, read.Head.Version, read.Head.Queue, null))));
        var steps = v.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal([S(steps[0], "id"), S(steps[2], "id")], read.Steps.OrderBy(s => s.Ordinal).Select(s => s.StepId));

        // The binding compares the stored start fingerprint: the same start is the same run, a changed one a conflict.
        var again = await client.StartAsync(input, new WorkflowStartOptions { BusinessId = "wf-vector" });
        Assert.Equal((false, start.RunId), (again.Created, again.RunId));
        Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, (await Assert.ThrowsAsync<WorkflowException>(() =>
            client.StartAsync(input with { N = 8 }, new WorkflowStartOptions { BusinessId = "wf-vector" }))).Code);

        // The next activation reloads the saved step and wait digests and replays them: no step runs again, no mismatch.
        await client.SignalAsync(start.RunId, "go", "yes", "m1");
        Assert.Equal("paid:1|keyed:1|yes", (await client.WaitForResultAsync<string>(start.RunId).WaitAsync(Long)).Value);
        Assert.Equal((1, 1, 2), (scripts.Count("charge"), scripts.Count("keyed"), scripts.Count("invoke:vector")));
    }
}
