using Runwick.Workflows;

namespace Runwick.Harness.Workflows;

/// <summary>Attribute snapshot order (24 §15.2), shared by every store.</summary>
internal static class AttributeOrder
{
    /// <summary>
    /// Two checkpoints of one attempt saved directly, snapshot 2 then snapshot 1 (as parallel steps whose saves arrive out of capture
    /// order): the newer value stays; snapshot 3 then goes through. Run by every store's data tests and the memory store's core test.
    /// </summary>
    public static async Task SnapshotsKeepTheirOrderAsync(IWorkflowStore store, Guid run, Guid attempt)
    {
        var ct = CancellationToken.None;
        var now = DateTimeOffset.UtcNow;
        async Task Save(string id, string status, long seq) => await store.SaveStepAsync(run, attempt, id,
            new SavedStep(id, 0, "step", id, null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1), [new(1, now, now, "succeeded", null)],
            new Dictionary<string, string> { ["status"] = status }, ct, attributeSeq: seq);
        async Task<string?> Status() => (await store.LoadAsync(run, attempt, ct)).Attributes.GetValueOrDefault("status");

        await Save("b", "new", 2);
        await Save("a", "old", 1);
        Assert.Equal("new", await Status());
        Assert.Equal(["a", "b"], (await store.LoadAsync(run, attempt, ct)).Steps.Select(s => s.StepId).Order().ToArray());
        await Save("c", "newest", 3);
        Assert.Equal("newest", await Status());
    }
}
