using Microsoft.Extensions.DependencyInjection;
using Runwick.Core.Tests.Support;
using Runwick.Registration;
using Runwick.Workflows;

namespace Runwick.Core.Tests;

/// <summary>
/// WF01 invalid registrations (24 §3, §10, §13.5): each is refused at start-up with <c>invalid_workflow</c>, before any run can use it,
/// and a valid registration beside it is not affected.
/// </summary>
[Trait("Category", "Pure")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowRegistrationTests
{
    static IReadOnlyList<ConfigurationError> Errors(Action<RunwickBuilder> configure) => TestHost.FailApp(configure).Errors;

    static void Refused(Action<RunwickBuilder> configure, string subject, string message)
    {
        var error = Assert.Single(Errors(configure));
        Assert.Equal((RunwickErrorCodes.InvalidWorkflow, subject), (error.Code, error.Subject));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Typed_registration_shares_validation_and_capabilities_with_discovered_workflows()
    {
        var registry = TestHost.CompileApp(b => b.AddWorkflow<GoodV1, string, GoodHandler>().AddWorkflow<GoodV2, GoodHandler>());
        Assert.Equal(2, registry.ByType(typeof(WorkflowActivation))!.Routes.Count);
        Refused(b => b.AddWorkflow<GoodV1, string, GoodHandler>().AddWorkflow<GoodV1, GoodHandler>(), "test.reg.good", "registered twice");
        Refused(b => b.AddWorkflow<GoodV1, string, NamesWithoutUndo>(), "test.reg.good", "[Compensates]");
        Refused(b => b.AddWorkflow<ZeroTimeout, string, ZeroTimeoutHandler>(), "test.reg.zero", "[WorkflowTimeout]");
    }

    [Fact]
    public void Typed_registration_binds_cleanup_and_compensation()
    {
        var services = new ServiceCollection();
        services.AddRunwick(TestHost.App(b => b.AddWorkflow<GoodV1, string, UndoWithNames>()));
        using var provider = services.BuildServiceProvider();
        var definition = Assert.Single(provider.GetRequiredService<WorkflowRegistry>().All);
        Assert.NotNull(definition.Cleanup);
        Assert.NotNull(definition.Compensate);
        Assert.Equal("charge", Assert.Single(definition.Undoable));
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void A_valid_workflow_compiles_and_two_versions_of_one_name_coexist()
    {
        var registry = TestHost.CompileApp(b => b.AddWorkflow<GoodV1, GoodHandler>().AddWorkflow<GoodV2, GoodHandler>());
        var activation = registry.ByType(typeof(WorkflowActivation))!;
        Assert.Equal(2, activation.Routes.Count); // one decode route per registered version (24 §10)
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void A_duplicate_name_and_version_is_refused()
    {
        Refused(b => b.AddWorkflow<GoodV1, GoodHandler>().AddWorkflow<SameAsGoodV1, OtherHandler>(), "test.reg.good", "registered twice");
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void Two_versions_with_the_same_capability_number_are_refused()
    {
        // Found by search: these two (name, version) pairs share a capability number, so one worker could not tell their activations apart.
        Assert.Equal(WorkflowValues.Capability("test.clash", 3685), WorkflowValues.Capability("test.clash", 90393));
        Refused(b => b.AddWorkflow<ClashA, ClashHandler>().AddWorkflow<ClashB, ClashHandler>(), "test.clash", "same capability number");
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void A_missing_or_invalid_name_or_version_is_refused()
    {
        const string Needs = "needs [WorkflowName] with a valid name";
        Refused(b => b.AddWorkflow<Unnamed, UnnamedHandler>(), nameof(Unnamed), Needs);
        Refused(b => b.AddWorkflow<BadName, BadNameHandler>(), nameof(BadName), Needs);
        Refused(b => b.AddWorkflow<VersionZero, VersionZeroHandler>(), nameof(VersionZero), Needs);
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void A_handler_that_does_not_implement_the_workflow_contract_is_refused()
    {
        Refused(b => b.AddWorkflow<GoodV1, NotAHandler>(), nameof(GoodV1), "must implement IWorkflowHandler");
        Refused(b => b.AddWorkflow<GoodV1, OtherHandler>(), nameof(GoodV1), "must implement IWorkflowHandler"); // handles another input only
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void A_handler_with_two_result_types_for_one_input_is_refused_as_ambiguous()
    {
        Refused(b => b.AddWorkflow<TwoResults, TwoResultsHandler>(), "test.reg.two", "more than one result type");
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void A_zero_or_negative_workflow_timeout_is_refused()
    {
        Refused(b => b.AddWorkflow<ZeroTimeout, ZeroTimeoutHandler>(), "test.reg.zero", "[WorkflowTimeout] must be positive");
        Refused(b => b.AddWorkflow<NegativeTimeout, NegativeTimeoutHandler>(), "test.reg.negative", "[WorkflowTimeout] must be positive");
        TestHost.CompileApp(b => b.AddWorkflow<OneSecond, OneSecondHandler>());
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void Compensation_and_its_step_names_must_come_together()
    {
        Refused(b => b.AddWorkflow<GoodV1, NamesWithoutUndo>(), "test.reg.good", "[Compensates]");
        Refused(b => b.AddWorkflow<GoodV1, UndoWithoutNames>(), "test.reg.good", "[Compensates]");
        TestHost.CompileApp(b => b.AddWorkflow<GoodV1, UndoWithNames>());
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void Every_invalid_registration_is_reported_together_and_the_valid_one_beside_them_is_not()
    {
        var errors = Errors(b => b.AddWorkflow<GoodV2, GoodHandler>().AddWorkflow<Unnamed, UnnamedHandler>()
            .AddWorkflow<ZeroTimeout, ZeroTimeoutHandler>().AddWorkflow<GoodV1, UndoWithoutNames>());
        Assert.Equal([nameof(Unnamed), "test.reg.good", "test.reg.zero"], errors.Select(e => e.Subject).Order(StringComparer.Ordinal));
        Assert.All(errors, e => Assert.Equal(RunwickErrorCodes.InvalidWorkflow, e.Code));
    }

    [Fact]
    [Trait("Case", "WF01")]
    public void An_invalid_business_id_is_refused_at_the_call()
    {
        var jobs = TestHost.CompileApp(b => b.AddWorkflow<GoodV1, GoodHandler>());
        var registry = new WorkflowRegistry([new WorkflowDefinition("test.reg.good", 1, typeof(GoodV1), typeof(string), typeof(GoodHandler),
            (_, _, _, _) => Task.FromResult<object?>(null))]);
        foreach (var bad in (string[])["", "a\u0001b", new string('k', 513)])
        {
            Assert.Throws<ArgumentException>(() => registry.NewRun(new GoodV1(), jobs, bad, null));
        }

        Assert.Equal(new string('k', 512), registry.NewRun(new GoodV1(), jobs, new string('k', 512), null).Run.BusinessId);
    }

    // ------------------------------------------------------------------ fixtures

    [WorkflowName("test.reg.good")]
    public sealed record GoodV1 : IWorkflow<string>;

    [WorkflowName("test.reg.good", Version = 2)]
    public sealed record GoodV2 : IWorkflow<string>;

    [WorkflowName("test.reg.good")]
    public sealed record SameAsGoodV1 : IWorkflow<string>;

    public sealed class GoodHandler : IWorkflowHandler<GoodV1, string>, IWorkflowHandler<GoodV2, string>
    {
        public Task<string> RunAsync(GoodV1 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("1");

        public Task<string> RunAsync(GoodV2 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("2");
    }

    public sealed class OtherHandler : IWorkflowHandler<SameAsGoodV1, string>
    {
        public Task<string> RunAsync(SameAsGoodV1 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    public sealed class NotAHandler;

    [WorkflowName("test.clash", Version = 3685)]
    public sealed record ClashA : IWorkflow<string>;

    [WorkflowName("test.clash", Version = 90393)]
    public sealed record ClashB : IWorkflow<string>;

    public sealed class ClashHandler : IWorkflowHandler<ClashA, string>, IWorkflowHandler<ClashB, string>
    {
        public Task<string> RunAsync(ClashA input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("a");

        public Task<string> RunAsync(ClashB input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("b");
    }

    public sealed record Unnamed : IWorkflow<string>;

    public sealed class UnnamedHandler : IWorkflowHandler<Unnamed, string>
    {
        public Task<string> RunAsync(Unnamed input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    [WorkflowName("bad name")]
    public sealed record BadName : IWorkflow<string>;

    public sealed class BadNameHandler : IWorkflowHandler<BadName, string>
    {
        public Task<string> RunAsync(BadName input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    [WorkflowName("test.reg.v0", Version = 0)]
    public sealed record VersionZero : IWorkflow<string>;

    public sealed class VersionZeroHandler : IWorkflowHandler<VersionZero, string>
    {
        public Task<string> RunAsync(VersionZero input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    [WorkflowName("test.reg.two")]
    public sealed record TwoResults : IWorkflow<string>, IWorkflow<int>;

    public sealed class TwoResultsHandler : IWorkflowHandler<TwoResults, string>, IWorkflowHandler<TwoResults, int>
    {
        Task<string> IWorkflowHandler<TwoResults, string>.RunAsync(TwoResults input, IWorkflowContext wf, CancellationToken cancellationToken) =>
            Task.FromResult("x");

        Task<int> IWorkflowHandler<TwoResults, int>.RunAsync(TwoResults input, IWorkflowContext wf, CancellationToken cancellationToken) =>
            Task.FromResult(1);
    }

    [WorkflowName("test.reg.zero")]
    [WorkflowTimeout]
    public sealed record ZeroTimeout : IWorkflow<string>;

    public sealed class ZeroTimeoutHandler : IWorkflowHandler<ZeroTimeout, string>
    {
        public Task<string> RunAsync(ZeroTimeout input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    [WorkflowName("test.reg.negative")]
    [WorkflowTimeout(Hours = 1, Minutes = -61)]
    public sealed record NegativeTimeout : IWorkflow<string>;

    public sealed class NegativeTimeoutHandler : IWorkflowHandler<NegativeTimeout, string>
    {
        public Task<string> RunAsync(NegativeTimeout input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    [WorkflowName("test.reg.second")]
    [WorkflowTimeout(Seconds = 1)]
    public sealed record OneSecond : IWorkflow<string>;

    public sealed class OneSecondHandler : IWorkflowHandler<OneSecond, string>
    {
        public Task<string> RunAsync(OneSecond input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    [Compensates("charge")]
    public sealed class NamesWithoutUndo : IWorkflowHandler<GoodV1, string>
    {
        public Task<string> RunAsync(GoodV1 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");
    }

    public sealed class UndoWithoutNames : IWorkflowHandler<GoodV1, string>, IWorkflowCompensation<GoodV1>
    {
        public Task<string> RunAsync(GoodV1 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");

        public Task CompensateAsync(GoodV1 input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Compensates("charge")]
    public sealed class UndoWithNames : IWorkflowHandler<GoodV1, string>, IWorkflowCompensation<GoodV1>, IWorkflowCleanup<GoodV1>
    {
        public Task OnAbandonedAsync(GoodV1 input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<string> RunAsync(GoodV1 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("x");

        public Task CompensateAsync(GoodV1 input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
