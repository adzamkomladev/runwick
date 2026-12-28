using System.Reflection;
using System.Text.Json.Serialization;
using Runwick.Core.Tests.Support;
using Runwick.Serialization;

namespace Runwick.Core.Tests;

[Trait("Category", "Pure")]
public sealed class GeneratedJsonTests
{
    [Theory]
    [InlineData(typeof(Runwick.Samples.Contracts.SendWelcomeEmail))]
    [InlineData(typeof(Runwick.Samples.Contracts.BuildReport))]
    public void Contract_library_generates_metadata_for_named_and_fluent_jobs(Type payload)
    {
        var metadata = payload.Assembly.GetCustomAttribute<WorkflowJsonAttribute>();
        Assert.NotNull(metadata);
        Assert.NotNull(metadata.Context.GetTypeInfo(payload));
    }

    [Fact]
    public void Generated_metadata_is_local_to_the_registry_and_preserves_wire_bytes()
    {
        var registry = TestHost.CompileApp(b =>
        {
            b.AddJsonTypeInfoResolver(PayloadJson.Default).AddJsonEnum<Mood>();
            b.AddJob<EnumJob>();
        });
        var profile = Assert.Single(registry.Compiled).Profile;
        Assert.Contains(PayloadJson.Default, profile.Options.TypeInfoResolverChain);
        Assert.DoesNotContain(PayloadJson.Default, RunwickJsonProfile.V1.Options.TypeInfoResolverChain);
        var job = new EnumJob(Mood.Angry);
        var bytes = TestHost.Preparer(registry).Prepare(job).Intent.PayloadUtf8;
        Assert.Equal("""{"mood":"Angry"}""", TestHost.Utf8(bytes));
        Assert.Equal(job, profile.Deserialize(bytes, typeof(EnumJob)));
        Assert.Throws<PayloadValidationException>(() => profile.Deserialize("""{"mood":1}"""u8, typeof(EnumJob)));
    }

    [Fact]
    public void Generated_metadata_preserves_strict_unicode_validation()
    {
        var profile = new RunwickJsonProfile([PayloadJson.Default]);
        var invalid = new WelcomeEmail(Guid.Empty, "\ud800");
        var error = Assert.Throws<PayloadValidationException>(() => profile.Serialize(invalid, typeof(WelcomeEmail)));
        Assert.Equal("payload_invalid_utf8", error.Code);
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WelcomeEmail))]
[JsonSerializable(typeof(EnumJob))]
internal sealed partial class PayloadJson : JsonSerializerContext;
