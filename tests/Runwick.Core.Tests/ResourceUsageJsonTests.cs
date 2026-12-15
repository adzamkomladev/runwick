using Runwick.Management;
using Runwick.Worker;

namespace Runwick.Core.Tests;

public sealed class ResourceUsageJsonTests
{
    [Fact]
    public void Process_usage_preserves_large_counters_and_ignores_new_fields()
    {
        var usage = new AttemptResourceUsage(1, long.MaxValue, 3, 4, 5, 6);
        var json = ResourceUsageJson.Write(usage);
        Assert.Equal(usage, ResourceUsageJson.Read(json));
        Assert.Equal(usage, ResourceUsageJson.Read(json.Insert(1, "\"extra\":true,")));
    }

    [Theory]
    [InlineData("\"cpuUs\":1", "\"cpuUs\":1,\"cpuUs\":2")]
    [InlineData("\"cpuUs\":1", "\"cpuUs\":null")]
    [InlineData("\"cpuUs\":1", "\"cpuUs\":9223372036854775808")]
    [InlineData("\"cpuUs\":1", "\"unrelated\":1")]
    [InlineData("\"v\":1", "\"v\":2")]
    [InlineData("\"overlap\":6", "\"overlap\":\"6\"")]
    public void Damaged_usage_is_absent_instead_of_failing_the_attempt_read(string field, string damaged)
    {
        var json = ResourceUsageJson.Write(new AttemptResourceUsage(1, 2, 3, 4, 5, 6));
        Assert.Null(ResourceUsageJson.Read(json.Replace(field, damaged, StringComparison.Ordinal)));
    }
}
