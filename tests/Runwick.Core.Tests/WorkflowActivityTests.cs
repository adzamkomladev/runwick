using System.Text;
using System.Text.Json;
using Runwick.Protocol;
using Runwick.Worker;
using Runwick.Workflows;

namespace Runwick.Core.Tests;

public sealed class WorkflowActivityTests
{
    [Fact]
    public void Renewal_omits_unsuitable_names_without_truncating_or_replacing_them()
    {
        var activity = new WorkflowActivity();
        var prefix = new string('a', 254);
        var valid = prefix + "🚚";
        activity.Begin("oversized", valid + "x");
        activity.Begin("malformed", prefix + '\ud800');
        activity.Begin("control", "a\nb");
        activity.Begin("blank", "  ");
        Assert.Null(activity.Snapshot());

        activity.Begin("valid", valid);
        activity.Begin("replacement", prefix + '\ufffd');
        var sample = JsonSerializer.Deserialize(activity.Snapshot()!, WorkflowActivityJson.Default.Steps)!;
        Assert.Equal(2, sample.Count);
        Assert.Equal(valid, sample["valid"]);
        Assert.Equal(prefix + '\ufffd', sample["replacement"]);

        activity.End("valid");
        activity.End("replacement");
        Assert.Null(activity.Snapshot());
    }

    [Fact]
    public void Fully_escaped_parallel_names_fit_in_a_renewal_wave()
    {
        var activity = new WorkflowActivity();
        var name = new string('界', 256);
        for (var i = 0; i < 10; i++)
        {
            activity.Begin(WorkflowValues.Id("step", name, null, i), i == 0 ? name + "x" : name);
        }

        var json = activity.Snapshot()!;
        var sample = JsonSerializer.Deserialize(json, WorkflowActivityJson.Default.Steps)!;
        Assert.Equal(8, sample.Count);
        Assert.All(sample.Values, value => Assert.Equal(name, value));
        Assert.InRange(Encoding.UTF8.GetByteCount(json), 1, 13 * 1024);
        // Redis also embeds the JSON as a string in its lease array.
        var escapedBytes = JsonEncodedText.Encode(json).EncodedUtf8Bytes.Length;
        Assert.True(escapedBytes * ILeaseBatchStore.MaxLeases < 1024 * 1024);
    }
}
