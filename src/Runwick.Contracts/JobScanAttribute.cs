using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Runwick;

/// <summary>Assembly registrations emitted by the Runwick C# generator for trimmed and native hosts.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class JobScanAttribute : Attribute
{
    public abstract void RegisterJobs(IJobScanBuilder builder);

    public abstract void RegisterHandlers(IJobScanBuilder builder);
}

/// <summary>Receives strongly typed registrations from a generated assembly scan.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IJobScanBuilder
{
    void AddJob<TJob>() where TJob : class, IQueueJob;

    void AddHandler<TJob, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where TJob : class, IQueueJob
        where THandler : class, IJobHandler<TJob>;
}
