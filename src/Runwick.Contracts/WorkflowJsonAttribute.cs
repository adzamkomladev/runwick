using System.Text.Json.Serialization;

namespace Runwick;

/// <summary>Supplies generated payload metadata for an assembly or a standalone workflow input.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, Inherited = false)]
public abstract class WorkflowJsonAttribute : Attribute
{
    private protected WorkflowJsonAttribute() { }

    internal abstract JsonSerializerContext Context { get; }
}

/// <summary>Associates a workflow input with its source-generated JSON metadata context.</summary>
public sealed class WorkflowJsonAttribute<TContext> : WorkflowJsonAttribute where TContext : JsonSerializerContext, new()
{
    static readonly TContext Metadata = new();

    internal override JsonSerializerContext Context => Metadata;
}

/// <summary>Supplies a strict string enum converter for an assembly or a standalone workflow input.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public abstract class WorkflowJsonEnumAttribute : Attribute
{
    private protected WorkflowJsonEnumAttribute() { }

    internal abstract Type EnumType { get; }

    internal abstract JsonConverter Converter { get; }
}

/// <summary>Identifies a payload enum in a workflow input for standalone start intents.</summary>
public sealed class WorkflowJsonEnumAttribute<TEnum> : WorkflowJsonEnumAttribute where TEnum : struct, Enum
{
    internal override Type EnumType => typeof(TEnum);

    internal override JsonConverter Converter => new JsonStringEnumConverter<TEnum>(allowIntegerValues: false);
}

/// <summary>Exposes the payload types a generated context can bind by their recorded workflow names.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public interface IRunwickJsonTypes
{
    IReadOnlyList<Type> PayloadTypes { get; }
}
