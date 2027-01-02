using System.Text;

namespace Runwick.Workflows;

/// <summary>One invocation's view of a named stop. Parallel saves can return out of order.
/// The final park compares the name again under the ownership fence.</summary>
internal sealed class StepStop(RunSnapshot run)
{
    readonly object _gate = new();
    string? _target = run.StopBefore;
    long _revision;
    readonly IReadOnlyList<SavedStep> _claimed = run.Steps;
    bool _passed = run.StopBefore is { } name && HasStep(run.Steps, name);

    // Keep only name references. The usual single-step invocation needs no collection.
    string? _first;
    HashSet<string>? _others;

    // Keep complete names usable for a named pause. JSON replaces malformed
    // surrogates, which could otherwise turn one step into another's name.
    public static bool IsValidTarget(string name)
    {
        if (name.Length > 256 || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        for (var i = 0; i < name.Length;)
        {
            if (!Rune.TryGetRuneAt(name, i, out var rune) || Rune.IsControl(rune))
            {
                return false;
            }

            i += rune.Utf16SequenceLength;
        }

        return true;
    }

    static bool HasStep(IReadOnlyList<SavedStep> steps, string name) =>
        steps.Any(s => s.Kind == "step" && s.Name == name);

    public void Observe(long revision, string? name)
    {
        lock (_gate)
        {
            if (revision <= _revision)
            {
                return;
            }

            if (_target != name)
            {
                _passed = name is not null && (name == _first || _others?.Contains(name) == true || HasStep(_claimed, name));
                _target = name;
            }

            _revision = revision;
        }
    }

    public string? Before(string name)
    {
        lock (_gate)
        {
            // A stopped body releases its slot without a checkpoint. Close
            // admission here so queued siblings cannot start in its place.
            _passed |= name == _target;
            if (_passed)
            {
                return _target;
            }

            // A sibling checkpoint can report a stop while this body is
            // still running. Record admission before letting the body start.
            _first ??= name;
            if (name != _first)
            {
                (_others ??= new(StringComparer.Ordinal)).Add(name);
            }

            return null;
        }
    }
}
