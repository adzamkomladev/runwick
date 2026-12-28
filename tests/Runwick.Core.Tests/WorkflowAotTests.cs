using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Core.Tests.Support;
using Runwick.Workflows;

namespace Runwick.Core.Tests;

[Trait("Category", "Pure")]
public sealed class WorkflowAotTests
{
    [Fact]
    public void Standalone_intent_uses_the_declared_context_and_preserves_wire_format()
    {
        var input = new IntentInput(Mood.Angry, DateTime.UnixEpoch);
        var attributes = new Dictionary<string, string> { ["region"] = "east" };
        var intent = WorkflowStartIntent.For(input, "sale-1", attributes);
        Assert.Equal("test.intent", intent.Workflow);
        Assert.Equal("sale-1", intent.BusinessId);
        Assert.Same(attributes, intent.Attributes);
        Assert.Equal("""{"mood":"Angry","at":"1970-01-01T00:00:00Z"}""", intent.Input.GetRawText());
    }

    [Fact]
    public void Missing_enum_metadata_cannot_silently_change_the_payload_to_a_number()
    {
        var error = Assert.Throws<NotSupportedException>(() => WorkflowStartIntent.For(new MissingEnum(Mood.Angry)));
        Assert.Contains("WorkflowJsonEnum<Mood>", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Generated_intents_enforce_the_workflow_input_limit()
    {
        var error = Assert.Throws<WorkflowException>(() => WorkflowStartIntent.For(new LargeInput(new string('x', 300 * 1024))));
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, error.Code);
    }

    [Fact]
    public async Task Short_registration_invokes_the_matching_explicit_handler_for_each_input()
    {
        var services = new ServiceCollection();
        services.AddRunwick(TestHost.App(b => b.AddWorkflow<BaseInput, BothHandlers>().AddWorkflow<DerivedInput, BothHandlers>()));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var registry = provider.GetRequiredService<WorkflowRegistry>();
        var first = registry.ForInput(typeof(BaseInput))!;
        var second = registry.ForInput(typeof(DerivedInput))!;
        Assert.Equal(typeof(int), second.ResultType);
        Assert.Equal(1, await first.Invoke(scope.ServiceProvider, new BaseInput(), null!, TestContext.Current.CancellationToken));
        Assert.Equal(2, await second.Invoke(scope.ServiceProvider, new DerivedInput(), null!, TestContext.Current.CancellationToken));
    }

    [WorkflowName("test.base")]
    public record BaseInput : IWorkflow<int>;

    [WorkflowName("test.derived")]
    public sealed record DerivedInput : BaseInput;

    public sealed class BothHandlers : IWorkflowHandler<BaseInput, int>, IWorkflowHandler<DerivedInput, int>
    {
        Task<int> IWorkflowHandler<BaseInput, int>.RunAsync(BaseInput input, IWorkflowContext wf, CancellationToken cancellationToken) =>
            Task.FromResult(1);

        Task<int> IWorkflowHandler<DerivedInput, int>.RunAsync(DerivedInput input, IWorkflowContext wf, CancellationToken cancellationToken) =>
            Task.FromResult(2);
    }
}

[WorkflowName("test.intent")]
[WorkflowJson<IntentJson>]
[WorkflowJsonEnum<Mood>]
internal sealed record IntentInput(Mood Mood, DateTime At) : IWorkflow<int>;

[WorkflowName("test.missing-enum")]
[WorkflowJson<IntentJson>]
internal sealed record MissingEnum(Mood Mood) : IWorkflow<int>;

[WorkflowName("test.large-input")]
[WorkflowJson<IntentJson>]
internal sealed record LargeInput(string Text) : IWorkflow<int>;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(IntentInput))]
[JsonSerializable(typeof(LargeInput))]
[JsonSerializable(typeof(MissingEnum))]
internal sealed partial class IntentJson : JsonSerializerContext;
