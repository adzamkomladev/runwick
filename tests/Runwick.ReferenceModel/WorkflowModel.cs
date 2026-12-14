using System.Globalization;
using System.Text;

namespace Runwick.ReferenceModel;

// An independent workflow state machine (plan item 1, WF11 "compare to the oracle"). Every rule is taken from spec 24, never from the
// stores: runs and their states (§4), activations and the claim rules (§2.3), steps and attempts (§2.5, §4), waits (event, FIFO read,
// sleep, any/all groups, §7), the inbox and signal handling (§7.3), cancellation and cleanup (§8), pause and resume (§13.2), retry and
// supply (§13.3), rerun and fork generations (§13.4, §13.5), command receipts and history (§13.1) and the start binding (§3). Points the
// spec leaves open are marked "spec silent" and are not compared (see WfObserved masks).

/// <summary>One instruction of a model workflow script; the real handler of a sweep implements the same script by hand.</summary>
public abstract record WfInstr;

/// <summary>A non-durable pause on the run's first invocation only, released by the test (not a store operation).</summary>
public sealed record WfGate : WfInstr;

/// <summary>A step. <paramref name="BodyGate"/>: the first body call waits for the test. <paramref name="FailFirst"/>: the first body call
/// throws a permanent failure with that code (24 §3), every later call succeeds.</summary>
public sealed record WfStep(string Name, bool BodyGate = false, string? FailFirst = null) : WfInstr;

/// <summary>A one-shot event wait (or, with <paramref name="Read"/>, a FIFO read, 24 §7.2), with a timer when <paramref name="Timed"/>.</summary>
public sealed record WfEvent(string Event, bool Timed = false, bool Read = false) : WfInstr;

/// <summary>An <c>any</c> or <c>all</c> group over uncorrelated addresses (24 §7.2), without a timeout.</summary>
public sealed record WfGroup(string Kind, IReadOnlyList<string> Members) : WfInstr;

/// <summary>A durable sleep (always with a timer).</summary>
public sealed record WfSleep : WfInstr;

/// <summary>The handler body, and the cleanup steps <c>OnAbandonedAsync</c> runs (the sweep handlers always implement the cleanup).</summary>
public sealed record WfScript(IReadOnlyList<WfInstr> Body, IReadOnlyList<string> Cleanup);

/// <summary>An external command of a sweep step: what a client, an operator, the test or the clock does.</summary>
public abstract record WfCmd;

/// <summary>A client start under the sweep's business ID with the input labelled <paramref name="Input"/>.</summary>
/// <summary>
/// A start of the run's business ID with the labelled input. With <paramref name="Command"/>, a management start under that command ID
/// (24 §14.1); <paramref name="OtherBusiness"/> sends it under another business ID (only modelled for a command whose receipt exists).
/// </summary>
public sealed record WfStart(string Input, string? Command = null, bool OtherBusiness = false) : WfCmd;

public sealed record WfSignal(string Event, string MessageId) : WfCmd;

/// <summary><c>IWorkflowClient.CancelAsync</c> (24 §8).</summary>
public sealed record WfClientCancel : WfCmd;

/// <summary>
/// An operator command (24 §13): <c>Pause</c>, <c>Resume</c>, <c>Cancel</c>, <c>RetryStep</c>, <c>SupplyResult</c>, <c>Rerun</c> or
/// <c>Fork</c> on <paramref name="Step"/>. <paramref name="Key"/> names the command ID: a resend uses the same key and body. The expected
/// revision is the one read when the key was first issued; with <paramref name="RetryOnConflict"/> the operator re-reads until it fits.
/// </summary>
public sealed record WfControl(string Kind, string Key, string? Step = null, bool RetryOnConflict = false) : WfCmd;

/// <summary>The test releases the handler gate, or (<paramref name="Body"/>) the step body gate.</summary>
public sealed record WfRelease(bool Body = false) : WfCmd;

/// <summary>Store time passes the due time of the wait labelled <paramref name="Wait"/>: its timer job may now run (24 §2.2).</summary>
public sealed record WfClock(string Wait) : WfCmd;

/// <summary>Wait labels shared by the model and the store readers: kind and address, then the occurrence in creation order.</summary>
public static class WfLabels
{
    public static string Prefix(string kind, string? eventName) =>
        kind is "event" or "read" or "member" ? kind + ":" + eventName : kind;
}

/// <summary>A run as the store readers see it and as the model renders it: the facets both can state, in one canonical text.</summary>
public sealed record WfObserved(
    string State, bool Paused, string? AbandonReason, string? CleanupState, string? ErrorCode, int Generation, string? Input,
    IReadOnlyList<(string Kind, string Name, string State, int Generation)> Steps,
    IReadOnlyList<(string Step, int Attempt, bool Succeeded)> Attempts,
    IReadOnlyList<(string Label, string State)> Waits,
    IReadOnlyList<(string MessageId, string Event, bool Consumed)> Inbox,
    IReadOnlyList<string> Superseded,
    IReadOnlyList<string> History)
{
    static readonly HashSet<string> WithError = ["needs_attention", "failed", "cancelled", "timed_out"];

    static readonly HashSet<string> Terminal = ["completed", "failed", "cancelled", "timed_out", "continued"];

    /// <summary>
    /// The canonical text. <paramref name="maskedAttempts"/> are steps whose attempt rows the spec does not pin down (a supplied result, a
    /// rerun's numbering): their lines are left out on both sides. The error code shows only in states that carry one (24 §4, §8), and the
    /// pause flag only on an open run.
    /// </summary>
    public string Render(IReadOnlySet<string>? maskedAttempts = null)
    {
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture,
                $"run {State} paused={(Paused && !Terminal.Contains(State) ? 1 : 0)} abandon={AbandonReason ?? "-"} cleanup={CleanupState ?? "-"} error={(WithError.Contains(State) ? ErrorCode ?? "-" : "-")} gen={Generation} input={Input ?? "-"}"),
        };
        lines.AddRange(Steps.Select(s => string.Create(CultureInfo.InvariantCulture, $"step {s.Kind} {s.Name} {s.State} gen={s.Generation}")).Order(StringComparer.Ordinal));
        lines.AddRange(Attempts.Where(a => maskedAttempts is null || !maskedAttempts.Contains(a.Step))
            .Select(a => string.Create(CultureInfo.InvariantCulture, $"attempt {a.Step} #{a.Attempt} {(a.Succeeded ? "ok" : "fail")}")).Order(StringComparer.Ordinal));
        lines.AddRange(Waits.Select(w => $"wait {w.Label} {w.State}").Order(StringComparer.Ordinal));
        // In acceptance order, not sorted: which member of an any-group wins depends on it (24 §7.2), so the order is part of the state.
        lines.AddRange(Inbox.Select(m => $"msg {m.MessageId} {m.Event} {(m.Consumed ? "consumed" : "unconsumed")}"));
        lines.AddRange(Superseded.Select(s => "superseded " + s).Order(StringComparer.Ordinal));
        lines.AddRange(History.Select(h => "history " + h)); // in revision order
        return string.Join('\n', lines);
    }
}

/// <summary>The model's run. Deliberately independent from src/.</summary>
public sealed class WfModelRun
{
    internal sealed record Step(string Kind, string Name, string State, int Generation);

    internal sealed record Attempt(string Name, int N, bool Ok);

    internal sealed record Wait(string Label, string Kind, string? Event, string State, string? Group, bool Timer);

    internal sealed record Message(string Id, string Event, bool Consumed);

    public required WfScript Script { get; init; }

    internal bool Exists;
    internal string? Input;
    internal string State = "ready";
    internal bool Paused;
    internal string? Abandon;
    internal string? CleanupState;
    internal string? Error;
    internal int Generation = 1;
    internal List<Step> Steps = [];
    internal List<Attempt> Attempts = [];
    internal List<Wait> Waits = [];
    internal List<Message> Inbox = [];
    internal List<string> Superseded = [];
    internal List<string> History = [];

    /// <summary>Activation jobs not yet run: <c>wake</c> (start, signal, resume, operator) or <c>timer:&lt;wait label&gt;</c>.</summary>
    internal List<string> Jobs = [];

    /// <summary>Every activation job ever created for the run (24 §2.2: start, wakes, timers): the double-wake check.</summary>
    internal int JobsCreated;

    /// <summary>The activation that owns the run (state <c>running</c>); null when none. True: it runs the cleanup (24 §8).</summary>
    internal bool? Active;

    internal int Invocations;
    internal bool GateReleased;
    internal bool BodyReleased;
    internal Dictionary<string, int> Tries = [];
    internal Dictionary<string, int> BodyCalls = [];
    internal HashSet<string> DuePassed = [];
    internal HashSet<string> Masked = [];
    internal int Epoch;
    internal Dictionary<string, int> ReadEpoch = [];
    internal Dictionary<string, string> Receipts = [];
    internal Dictionary<string, string> StartReceipts = [];

    static readonly HashSet<string> TerminalStates = ["completed", "failed", "cancelled", "timed_out", "continued"];

    internal bool Terminal => TerminalStates.Contains(State);

    internal WfModelRun Clone() => new()
    {
        Script = Script, Exists = Exists, Input = Input, State = State, Paused = Paused, Abandon = Abandon, CleanupState = CleanupState, Error = Error,
        Generation = Generation, Steps = [.. Steps], Attempts = [.. Attempts], Waits = [.. Waits], Inbox = [.. Inbox], Superseded = [.. Superseded],
        History = [.. History], Jobs = [.. Jobs], JobsCreated = JobsCreated, Active = Active, Invocations = Invocations, GateReleased = GateReleased,
        BodyReleased = BodyReleased, Tries = new(Tries), BodyCalls = new(BodyCalls), DuePassed = [.. DuePassed], Masked = [.. Masked], Epoch = Epoch,
        ReadEpoch = new(ReadEpoch), Receipts = new(Receipts), StartReceipts = new(StartReceipts),
    };

    /// <summary>Everything, visible or not, for deduplicating explored states.</summary>
    internal string Key()
    {
        var b = new StringBuilder(Observe().Render());
        b.Append(CultureInfo.InvariantCulture, $"|{Exists}|{string.Join(',', Jobs.Order(StringComparer.Ordinal))}|{JobsCreated}|{Active}|{Invocations}|{GateReleased}|{BodyReleased}|");
        b.Append(string.Join(',', Tries.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key + "=" + t.Value))).Append('|');
        b.Append(string.Join(',', BodyCalls.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key + "=" + t.Value))).Append('|');
        b.Append(string.Join(',', DuePassed.Order(StringComparer.Ordinal))).Append('|').Append(string.Join(',', Masked.Order(StringComparer.Ordinal))).Append('|');
        b.Append(Epoch).Append('|').Append(string.Join(',', ReadEpoch.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key + "=" + t.Value))).Append('|');
        b.Append(string.Join(',', Receipts.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key + "=" + t.Value))).Append('|');
        b.Append(string.Join(',', StartReceipts.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => t.Key + "=" + t.Value)));
        return b.ToString();
    }

    /// <summary>The run's canonical text (<see cref="WfObserved.Render"/>), or <c>none</c> before it exists.</summary>
    public string Render() => Exists ? Observe().Render(Masked) : "none";

    internal WfObserved Observe() => new(State, Paused, Abandon, CleanupState, Error, Generation, Input,
        [.. Steps.Select(s => (s.Kind, s.Name, s.State, s.Generation))],
        [.. Attempts.Select(a => (a.Name, a.N, a.Ok))],
        [.. Waits.Select(w => (w.Label, w.State))],
        [.. Inbox.Select(m => (m.Id, m.Event, m.Consumed))],
        Superseded, History);

    public IReadOnlySet<string> MaskedAttempts => Masked;

    // ---- the worker (24 §2.2, §2.3): claims and one atomic store commit at a time

    /// <summary>Claims the pending job at <paramref name="index"/> (24 §2.3, §13.2). A stale activation finishes as a no-op.</summary>
    internal void Claim(int index)
    {
        var job = Jobs[index];
        Jobs.RemoveAt(index);
        if (job == "wake")
        {
            if (State != "ready")
            {
                return; // stale
            }

            if (Paused)
            {
                return; // held: ready with no activation job until resume (24 §13.2)
            }

            Begin();
            return;
        }

        var label = job["timer:".Length..];
        var i = Waits.FindIndex(w => w.Label == label);
        if (State != "waiting" || i < 0 || Waits[i].State != "open")
        {
            return; // the wait was answered, retired or superseded: a no-op
        }

        var w = Waits[i];
        Waits[i] = w with { State = w.Kind == "sleep" ? "resolved" : "timed_out" };
        if (w.Kind is "any" or "all")
        {
            Retire(m => m.Group == label); // a timeout closes the group and retires its open members (24 §7.2)
        }

        if (Paused)
        {
            State = "ready"; // the timer fired, its wake is held (24 §13.2)
            return;
        }

        Begin();
    }

    void Begin()
    {
        State = "running";
        Active = Abandon is not null; // a claim with a latched reason runs the cleanup (24 §8)
        Invocations++;
    }

    void Retire(Func<Wait, bool> which)
    {
        for (var i = 0; i < Waits.Count; i++)
        {
            if (Waits[i].State == "open" && which(Waits[i]))
            {
                Waits[i] = Waits[i] with { State = "retired" };
            }
        }
    }

    void Wake()
    {
        State = "ready";
        if (!Paused)
        {
            Jobs.Add("wake");
            JobsCreated++;
        }
    }

    Message? Oldest(string eventName) => Inbox.FirstOrDefault(m => !m.Consumed && m.Event == eventName);

    void Consume(Message m) => Inbox[Inbox.IndexOf(m)] = m with { Consumed = true };

    string NewLabel(string kind, string? eventName)
    {
        var prefix = WfLabels.Prefix(kind, eventName);
        return prefix + "#" + (Waits.Count(w => w.Label.StartsWith(prefix + "#", StringComparison.Ordinal)) + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The owning activation's next atomic commit (a step save, an in-activation resolution, a park, a finish). False when it is blocked on
    /// a test gate. Replay (saved steps and answered waits) commits nothing, so it is folded into the walk.
    /// </summary>
    internal bool Advance()
    {
        if (Active is true)
        {
            foreach (var name in Script.Cleanup)
            {
                if (!Steps.Any(s => s.Kind == "cleanup" && s.Name == name))
                {
                    Steps.Add(new Step("cleanup", name, "succeeded", Generation));
                    Attempts.Add(new Attempt(name, 1, true));
                    return true;
                }
            }

            State = Abandon!;
            CleanupState = "completed"; // the sweep handlers implement IWorkflowCleanup, so a cleanup always runs (24 §8)
            Error = Abandon == "cancelled" ? "workflow_cancelled" : "workflow_timed_out";
            Active = null;
            return true;
        }

        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        string Label(string kind, string? eventName)
        {
            var prefix = WfLabels.Prefix(kind, eventName);
            seen[prefix] = seen.GetValueOrDefault(prefix) + 1;
            return prefix + "#" + seen[prefix].ToString(CultureInfo.InvariantCulture);
        }

        foreach (var instr in Script.Body)
        {
            switch (instr)
            {
                case WfGate:
                    if (Invocations == 1 && !GateReleased)
                    {
                        return false;
                    }

                    break;

                case WfStep s:
                {
                    var saved = Steps.FirstOrDefault(x => x.Kind == "step" && x.Name == s.Name);
                    if (saved is { State: "succeeded" })
                    {
                        break;
                    }

                    if (saved is not null)
                    {
                        throw new InvalidOperationException($"model: saved {saved.State} step {s.Name} in a running activation");
                    }

                    if (Abandon is not null)
                    {
                        Active = true; // no new body once the reason is latched (24 §8)
                        return true;
                    }

                    if (s.BodyGate && BodyCalls.GetValueOrDefault(s.Name) == 0 && !BodyReleased)
                    {
                        return false;
                    }

                    var calls = BodyCalls[s.Name] = BodyCalls.GetValueOrDefault(s.Name) + 1;
                    var attempt = Tries[s.Name] = Tries.GetValueOrDefault(s.Name) + 1; // the try number carries on after a retry (24 §13.3)
                    var ok = s.FailFirst is null || calls > 1;
                    Attempts.Add(new Attempt(s.Name, attempt, ok));
                    if (ok)
                    {
                        Steps.Add(new Step("step", s.Name, "succeeded", Generation));
                        return true;
                    }

                    // A failed StepAsync parks the run in needs_attention with the step's code (24 §4).
                    Steps.Add(new Step("step", s.Name, "failed", Generation));
                    State = "needs_attention";
                    Error = s.FailFirst;
                    Active = null;
                    return true;
                }

                case WfEvent e:
                {
                    var label = Label(e.Read ? "read" : "event", e.Event);
                    var w = Waits.FirstOrDefault(x => x.Label == label);
                    if (w is { State: "resolved" or "timed_out" })
                    {
                        break;
                    }

                    if (w is not null)
                    {
                        throw new InvalidOperationException($"model: wait {label} {w.State} in a running activation");
                    }

                    // A message already in the inbox answers the wait in this invocation (24 §2.1), or the park finds it and consumes it
                    // instead of parking (24 §2.2): the same records either way.
                    if (Oldest(e.Event) is { } m)
                    {
                        Consume(m);
                        Waits.Add(new Wait(label, e.Read ? "read" : "event", e.Event, "resolved", null, e.Timed));
                        return true;
                    }

                    return Park([new Wait(label, e.Read ? "read" : "event", e.Event, "open", null, e.Timed)]);
                }

                case WfGroup g:
                {
                    var label = Label(g.Kind, null);
                    var members = g.Members.Select(m => (Event: m, Label: Label("member", m))).ToList();
                    var gw = Waits.FirstOrDefault(x => x.Label == label);
                    if (gw is { State: "resolved" or "timed_out" })
                    {
                        break;
                    }

                    if (gw is not null)
                    {
                        throw new InvalidOperationException($"model: group {label} {gw.State} in a running activation");
                    }

                    // Members match in acceptance order (24 §7.2).
                    if (g.Kind == "any")
                    {
                        if (Inbox.FirstOrDefault(m => !m.Consumed && g.Members.Contains(m.Event)) is { } first)
                        {
                            Consume(first);
                            Waits.Add(new Wait(label, "any", null, "resolved", null, false));
                            Waits.AddRange(members.Select(m => new Wait(m.Label, "member", m.Event, m.Event == first.Event ? "resolved" : "retired", label, false)));
                            return true;
                        }

                        return Park([new Wait(label, "any", null, "open", null, false), .. members.Select(m => new Wait(m.Label, "member", m.Event, "open", label, false))]);
                    }

                    var matched = members.Select(m => (m.Event, m.Label, Message: Oldest(m.Event))).ToList();
                    if (matched.All(m => m.Message is not null))
                    {
                        matched.ForEach(m => Consume(m.Message!));
                        Waits.Add(new Wait(label, "all", null, "resolved", null, false));
                        Waits.AddRange(matched.Select(m => new Wait(m.Label, "member", m.Event, "resolved", label, false)));
                        return true;
                    }

                    // Spec silent on whether a partial in-activation match is recorded before the park; the sweeps compare only settled
                    // states after every member arrived, where both readings agree.
                    matched.Where(m => m.Message is not null).ToList().ForEach(m => Consume(m.Message!));
                    return Park([new Wait(label, "all", null, "open", null, false),
                        .. matched.Select(m => new Wait(m.Label, "member", m.Event, m.Message is null ? "open" : "resolved", label, false))]);
                }

                case WfSleep:
                {
                    var label = Label("sleep", null);
                    var w = Waits.FirstOrDefault(x => x.Label == label);
                    if (w is { State: "resolved" })
                    {
                        break;
                    }

                    if (w is not null)
                    {
                        throw new InvalidOperationException($"model: sleep {label} {w.State} in a running activation");
                    }

                    return Park([new Wait(label, "sleep", null, "open", null, true)]);
                }

                default:
                    throw new InvalidOperationException("model: unknown instruction " + instr);
            }
        }

        // Return: a finish that finds a latched reason does not happen; the activation runs the cleanup (24 §8).
        if (Abandon is not null)
        {
            Active = true;
            return true;
        }

        State = "completed";
        Active = null;
        return true;
    }

    /// <summary>Park (24 §2.2): wait rows, a timer job per due wait, run <c>waiting</c>; refused by a latched reason (24 §8).</summary>
    bool Park(IReadOnlyList<Wait> waits)
    {
        if (Abandon is not null)
        {
            Active = true;
            return true;
        }

        foreach (var w in waits)
        {
            Waits.Add(w);
            if (w.Timer)
            {
                Jobs.Add("timer:" + w.Label);
                JobsCreated++;
            }
        }

        State = "waiting";
        Active = null;
        return true;
    }

    // ---- external commands

    /// <summary>A signal under the run lock, in the order of 24 §7.3. Returns the disposition.</summary>
    internal string Signal(string eventName, string messageId)
    {
        if (Inbox.Any(m => m.Id == messageId))
        {
            return "Duplicate";
        }

        if (Terminal)
        {
            return "RunClosed";
        }

        bool Address(Wait w) => w.Kind is "event" or "read" or "member" && w.Event == eventName;
        if (!Waits.Any(w => Address(w) && w.State == "open") && Waits.Any(w => w.Kind == "member" && w.Event == eventName))
        {
            return "Retired";
        }

        // Only a delivery resolved in this transition bypasses the pending buffer.
        var i = Waits.FindIndex(w => Address(w) && w.State == "open" && !DuePassed.Contains(w.Label));
        if ((State != "waiting" || i < 0) && Inbox.Count(m => !m.Consumed) >= 256)
        {
            return "InboxFull";
        }

        var message = new Message(messageId, eventName, false);
        Inbox.Add(message);
        if (State != "waiting")
        {
            return "Accepted"; // stored only: the next replay or park matches it
        }

        // The oldest open wait for the address that is not yet due (at equality the timeout wins, 24 §2.2).
        if (i < 0)
        {
            return "Accepted";
        }

        var w = Waits[i];
        Consume(message);
        Waits[i] = w with { State = "resolved" };
        if (w.Kind == "member")
        {
            var g = Waits.FindIndex(x => x.Label == w.Group);
            if (Waits[g].Kind == "any")
            {
                Waits[g] = Waits[g] with { State = "resolved" };
                Retire(x => x.Group == w.Group);
            }
            else if (Waits.Any(x => x.Group == w.Group && x.State == "open"))
            {
                return "Accepted"; // a partial all-group match records without waking
            }
            else
            {
                Waits[g] = Waits[g] with { State = "resolved" };
            }
        }

        Wake();
        return "Accepted";
    }

    /// <summary>Latches an abandon reason (24 §8): first reason wins, open waits retire, a parked run wakes. False on a terminal run.</summary>
    internal bool Latch(string reason)
    {
        if (Terminal)
        {
            return false;
        }

        if (Abandon is null)
        {
            Abandon = reason;
            Retire(_ => true);
            if (State is "waiting" or "needs_attention")
            {
                Wake(); // spec silent on a paused run here; the sweeps never cancel one
            }
        }

        return true;
    }

    internal string Start(string input, string? command = null, bool otherBusiness = false)
    {
        // A management start checks its command's start receipt first (24 §14.1): another name, business ID or fingerprint under the
        // command ID is command_conflict and writes nothing; the same request goes on to the binding.
        var request = (otherBusiness ? "other/" : "own/") + input;
        if (command is not null && StartReceipts.TryGetValue(command, out var held))
        {
            if (held != request)
            {
                return "command_conflict";
            }
        }
        else if (otherBusiness)
        {
            throw new InvalidOperationException("model: a first start under another business ID makes another run (not modelled)");
        }

        if (Exists)
        {
            if (Input != input)
            {
                return "conflict"; // the start fingerprint covers the input (24 §3); a refused start writes no receipt (24 §14.1)
            }

            if (command is not null)
            {
                StartReceipts.TryAdd(command, request);
            }

            return "existing";
        }

        if (command is not null)
        {
            StartReceipts.TryAdd(command, request);
        }

        Exists = true;
        Input = input;
        State = "ready";
        Jobs.Add("wake");
        JobsCreated++;
        return "created";
    }

    /// <summary>
    /// An operator command (24 §13.1): a receipt replays; a stale revision conflicts and changes nothing; a refusal writes no receipt;
    /// an applied command bumps the revision and writes one history row. Effect words are compared only where the spec names them (pause).
    /// </summary>
    internal string Control(WfControl c, Func<WfModelRun, WfModelRun>? fork)
    {
        if (Receipts.ContainsKey(c.Key))
        {
            return "replayed";
        }

        if (!c.RetryOnConflict && ReadEpoch[c.Key] != Epoch)
        {
            return "conflict";
        }

        string Refused(string code) => "refused:" + code;
        string output;
        switch (c.Kind)
        {
            case "Pause":
                if (Terminal || Paused)
                {
                    return Refused(Paused && !Terminal ? "workflow_paused" : "workflow_run_closed");
                }

                Paused = true;
                output = State == "running" ? "applied:pause_requested" : "applied:paused";
                break;

            case "Resume":
                if (Terminal || !Paused)
                {
                    return Refused(Terminal ? "workflow_run_closed" : "workflow_not_paused");
                }

                Paused = false;
                if (State == "ready" && !Jobs.Contains("wake"))
                {
                    Jobs.Add("wake"); // exactly one activation for a held run (24 §13.2)
                    JobsCreated++;
                }

                output = "applied";
                break;

            case "Cancel":
                if (Terminal || Abandon is not null)
                {
                    return Refused(Terminal ? "workflow_run_closed" : "workflow_abandoned");
                }

                Latch("cancelled");
                output = "applied";
                break;

            case "RetryStep" or "SupplyResult":
            {
                if (Terminal || State != "needs_attention")
                {
                    return Refused(Terminal ? "workflow_run_closed" : "workflow_not_needs_attention");
                }

                var i = Steps.FindIndex(s => s.Kind == "step" && s.Name == c.Step && s.State == "failed");
                if (i < 0)
                {
                    return Refused("workflow_step_not_failed");
                }

                // The failed row moves to the superseded records and the run becomes ready with one activation (24 §13.3).
                Superseded.Add("step " + c.Step);
                Steps.RemoveAt(i);
                if (c.Kind == "SupplyResult")
                {
                    Steps.Add(new Step("step", c.Step!, "succeeded", Generation));
                    Masked.Add(c.Step!); // spec silent on whether a supplied result writes an attempt row
                }

                Wake(); // spec silent on a paused run here; the sweeps resume first
                output = "applied";
                break;
            }

            case "Rerun":
            {
                if (State is "ready" or "running" || Abandon is not null || State == "continued")
                {
                    return Refused("workflow_rerun_blocked"); // run_not_quiescent, run_abandoned, superseded_chain_member (24 §13.4)
                }

                if (Waits.Count > 0)
                {
                    throw new InvalidOperationException("model: a rerun over waits is not modelled (no sweep reruns a run that waited)");
                }

                // The selected step and every later one move to the superseded records; the generation advances.
                var cut = Steps.FindIndex(s => s.Kind == "step" && s.Name == c.Step);
                if (cut < 0)
                {
                    return Refused("workflow_rerun_blocked"); // step_not_found
                }

                foreach (var s in Steps.Skip(cut).Where(s => s.Kind == "step").ToList())
                {
                    Superseded.Add("step " + s.Name);
                    Steps.Remove(s);
                    Masked.Add(s.Name); // spec silent on a rerun's try numbering
                }

                Generation++;
                Error = null;
                Wake();
                output = "applied";
                break;
            }

            case "Fork":
            {
                if (fork is null)
                {
                    throw new InvalidOperationException("model: a fork needs the world");
                }

                // A new independent run of the same input with copies of the steps before the cut only; the source gets a history row
                // and a revision bump, nothing else (24 §13.5). The sweeps fork from the first step, so nothing is inherited.
                fork(new WfModelRun { Script = Script, Exists = true, Input = Input, State = "ready", BodyCalls = new(BodyCalls), GateReleased = true,
                    BodyReleased = true, Jobs = ["wake"], JobsCreated = 1 });
                output = "applied";
                break;
            }

            default:
                throw new InvalidOperationException("model: unknown control " + c.Kind);
        }

        Epoch++;
        History.Add("Workflow" + c.Kind);
        Receipts[c.Key] = output;
        return output;
    }
}

/// <summary>Every run a sweep step can see: the run under test, then any fork it made.</summary>
public sealed class WfWorld
{
    public List<WfModelRun> Runs { get; private init; } = [];

    public static WfWorld New(WfScript script) => new() { Runs = [new WfModelRun { Script = script }] };

    public WfWorld Clone() => new() { Runs = [.. Runs.Select(r => r.Clone())] };

    public int JobsCreated => Runs.Sum(r => r.JobsCreated);

    internal string Key() => string.Join("\n##\n", Runs.Select(r => r.Key()));

    /// <summary>Applies one external command to the run under test and returns its output.</summary>
    internal string Apply(WfCmd cmd)
    {
        var run = Runs[0];
        switch (cmd)
        {
            case WfStart s:
                return run.Start(s.Input, s.Command, s.OtherBusiness);
            case WfSignal s:
                return run.Signal(s.Event, s.MessageId);
            case WfClientCancel:
                return run.Latch("cancelled") ? "true" : "false";
            case WfControl c:
                return run.Control(c, f =>
                {
                    Runs.Add(f);
                    return f;
                });
            case WfRelease r:
                if (r.Body)
                {
                    run.BodyReleased = true;
                }
                else
                {
                    run.GateReleased = true;
                }

                return "";
            case WfClock c:
                foreach (var r in Runs)
                {
                    r.DuePassed.Add(c.Wait);
                }

                return "";
            default:
                throw new InvalidOperationException("model: unknown command " + cmd);
        }
    }

    /// <summary>The worker's possible next moves: an owning activation's commit, or a claim of any runnable job.</summary>
    internal IEnumerable<WfWorld> Moves()
    {
        for (var r = 0; r < Runs.Count; r++)
        {
            if (Runs[r].Active is not null)
            {
                var next = Clone();
                if (next.Runs[r].Advance())
                {
                    yield return next;
                }
            }

            var jobs = Runs[r].Jobs;
            for (var j = 0; j < jobs.Count; j++)
            {
                if (jobs.IndexOf(jobs[j]) != j)
                {
                    continue; // identical jobs give identical moves
                }

                if (jobs[j].StartsWith("timer:", StringComparison.Ordinal) && !Runs[r].DuePassed.Contains(jobs[j]["timer:".Length..]))
                {
                    continue; // a timer job runs only once its due time passed
                }

                var next = Clone();
                next.Runs[r].Claim(j);
                yield return next;
            }
        }
    }
}

/// <summary>One possible outcome of a sweep step: the world after it, and what each command answered.</summary>
public sealed record WfCandidate(WfWorld World, IReadOnlyList<string> Outputs);

/// <summary>
/// Explores every interleaving of a step's concurrent commands with the worker's moves, then lets the worker run until nothing is left
/// it can do without the test or the clock (gates and due times are commands). The result is every settled outcome the spec allows.
/// </summary>
public static class WfExplorer
{
    public static List<WfCandidate> Step(IEnumerable<WfWorld> from, IReadOnlyList<WfCmd> commands)
    {
        var results = new Dictionary<string, WfCandidate>(StringComparer.Ordinal);
        foreach (var start in from)
        {
            var world = start.Clone();
            foreach (var c in commands.OfType<WfControl>())
            {
                world.Runs[0].ReadEpoch.TryAdd(c.Key, world.Runs[0].Epoch); // every command of a step reads the revision before any is sent
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            Walk(world, commands, new string?[commands.Count], seen, results);
        }

        return [.. results.Values];
    }

    static void Walk(WfWorld world, IReadOnlyList<WfCmd> commands, string?[] outputs, HashSet<string> seen, Dictionary<string, WfCandidate> results)
    {
        var key = world.Key() + "\n@@" + string.Join('|', outputs.Select(o => o ?? "\u0000"));
        if (!seen.Add(key))
        {
            return;
        }

        if (outputs.All(o => o is not null))
        {
            foreach (var settled in Settle(world))
            {
                results.TryAdd(settled.Key() + "\n@@" + string.Join('|', outputs), new WfCandidate(settled, [.. outputs!]));
            }

            return;
        }

        for (var i = 0; i < commands.Count; i++)
        {
            if (outputs[i] is null)
            {
                var next = world.Clone();
                var o = (string?[])outputs.Clone();
                o[i] = next.Apply(commands[i]);
                Walk(next, commands, o, seen, results);
            }
        }

        foreach (var next in world.Moves())
        {
            Walk(next, commands, outputs, seen, results);
        }
    }

    static List<WfWorld> Settle(WfWorld world)
    {
        var leaves = new Dictionary<string, WfWorld>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<WfWorld>([world]);
        while (stack.Count > 0)
        {
            var w = stack.Pop();
            if (!seen.Add(w.Key()))
            {
                continue;
            }

            var any = false;
            foreach (var next in w.Moves())
            {
                any = true;
                stack.Push(next);
            }

            if (!any)
            {
                leaves.TryAdd(w.Key(), w);
            }
        }

        return [.. leaves.Values];
    }
}
