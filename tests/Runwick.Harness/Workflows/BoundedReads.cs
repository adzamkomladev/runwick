using Runwick.Workflows;

namespace Runwick.Harness.Workflows;

/// <summary>
/// Bounded history at claim (24 §2.2), shared by every store: a run with many large saved results and consumed messages is claimed
/// with metadata only, replay reads each value it needs once, and each claim reports exactly the waits that woke it (24 §19.4).
/// </summary>
internal static class BoundedReads
{
    public const int Steps = 20;

    public const int ValueSize = 32 * 1024;

    /// <summary>20 steps of 32 KiB each, then two events; the first carries a 16 KiB payload.</summary>
    public static void Script(SuiteScripts scripts) => scripts.Scripts["bounded"] = async (_, wf, _) =>
    {
        var total = 0;
        for (var i = 0; i < Steps; i++)
        {
            var c = (char)('a' + (i % 26));
            total += (await wf.StepAsync("big", () => Task.FromResult(new string(c, ValueSize)), key: i.ToString(System.Globalization.CultureInfo.InvariantCulture))).Length;
        }

        var go = await wf.WaitForEventAsync<string>("go");
        var again = await wf.WaitForEventAsync<string>("again");
        return $"{total}:{go.Value!.Length}:{again.Value}";
    };

    public static string GoPayload => new('g', 16 * 1024);

    public static string Expected => $"{Steps * ValueSize}:{16 * 1024}:x";

    /// <summary>The claims and value reads of <paramref name="run"/>, checked against what replay needs.</summary>
    public static void Check(CountingStore store, Guid run, WorkflowRunRead read)
    {
        var claims = store.Claims.Where(c => c.Snapshot.RunId == run && c.Snapshot.Activation is not null).ToList();
        Assert.Equal(3, claims.Count); // start, the go wake, the again wake
        var go = read.Waits.Single(w => w.EventName == "go").WaitId;
        var again = read.Waits.Single(w => w.EventName == "again").WaitId;
        var steps = read.Steps.Where(s => s.Name == "big").Select(s => s.StepId).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Steps, steps.Count);

        // No claim carries a step or wait result, or a consumed message: metadata only.
        foreach (var (_, s) in claims)
        {
            Assert.All(s.Steps, x => Assert.Null(x.Result));
            Assert.All(s.Waits, x => Assert.Null(x.Result));
            Assert.All(s.Inbox, m => Assert.Null(m.ConsumedByWait));
        }

        Assert.All(claims.Skip(1), c => Assert.Equal(steps, c.Snapshot.Steps.Where(x => x.Deferred).Select(x => x.StepId).Order(StringComparer.Ordinal)));

        // Each replay read each saved result once, and the consumed messages its waits returned.
        foreach (var (attempt, _) in claims.Skip(1))
        {
            var reads = store.Values.Where(v => v.Attempt == attempt).ToList();
            var stepIds = reads.Where(v => v.Source == "step").SelectMany(v => v.Ids).ToList();
            Assert.Equal(steps, stepIds.Order(StringComparer.Ordinal));
            Assert.Equal(Steps * (ValueSize + 2L), reads.Where(v => v.Source == "step").Sum(v => v.Bytes)); // each a JSON string: quotes
        }

        Assert.Equal([go], store.Values.Where(v => v.Attempt == claims[1].Attempt && v.Source == "message").SelectMany(v => v.Ids));
        Assert.Equal(new[] { again, go }.Order(StringComparer.Ordinal),
            store.Values.Where(v => v.Attempt == claims[2].Attempt && v.Source == "message").SelectMany(v => v.Ids).Order(StringComparer.Ordinal));

        // The waits that woke each claim, exactly: none at the start, then each signal's wait once.
        Assert.Equal([[], [go], [again]], claims.Select(c => c.Snapshot.Activation!.Woke.ToArray()));
    }
}
