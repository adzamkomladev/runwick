using System.Text.Json.Serialization;
using Runwick.Serialization;
using Runwick.Workflows;

namespace Runwick.Dashboard.Tests;

// The dashboard host disables reflection-based JSON. Signals and supplied step results
// must bind to the contract stored by the workflow, using the current host's metadata.
public sealed class WorkflowPayloadTests
{
    [Fact]
    public void Workflow_management_resolves_only_the_recorded_types_in_this_host()
    {
        Assert.False(RunwickJsonProfile.ReflectionEnabled);
        var codec = new WorkflowCodec(new RunwickJsonProfile([DashboardEventsJson.Default, DashboardResultsJson.Default]));
        var other = new WorkflowCodec(new RunwickJsonProfile([DashboardResultsJson.Default]));

        Assert.Equal(typeof(string), codec.ResolveType(typeof(string).FullName));
        Assert.Equal(typeof(int), codec.ResolveType(typeof(int).FullName));
        var answer = codec.ResolveType(typeof(DashboardApproval).FullName);
        Assert.Equal(typeof(DashboardApproval), answer);
        Assert.Equal(new DashboardApproval(42), Assert.IsType<DashboardApproval>(codec.Deserialize("""{"amount":42}"""u8.ToArray(), answer!)));

        Assert.Null(codec.ResolveType(null));
        Assert.Null(codec.ResolveType("system.string"));
        Assert.Null(codec.ResolveType(typeof(string).AssemblyQualifiedName));
        Assert.Null(codec.ResolveType(typeof(long).FullName));
        Assert.Null(other.ResolveType(typeof(DashboardApproval).FullName));
    }
}

internal sealed record DashboardApproval(int Amount);

[JsonSerializable(typeof(DashboardApproval))]
[JsonSerializable(typeof(string))]
internal sealed partial class DashboardEventsJson : JsonSerializerContext, IRunwickJsonTypes
{
    IReadOnlyList<Type> IRunwickJsonTypes.PayloadTypes { get; } = [typeof(DashboardApproval), typeof(string)];
}

// Having metadata alone does not expose a type for workflow repair.
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
internal sealed partial class DashboardResultsJson : JsonSerializerContext, IRunwickJsonTypes
{
    IReadOnlyList<Type> IRunwickJsonTypes.PayloadTypes { get; } = [typeof(int), typeof(string)];
}
