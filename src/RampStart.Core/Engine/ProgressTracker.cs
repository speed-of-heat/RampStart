namespace RampStart.Core.Engine;

public enum StepOutcome { Running, Done, Skipped, Warning, Failed }

public sealed record ProgressStep(string Text, StepOutcome Outcome, string? Note);

/// <summary>Immutable snapshot of a phase's progress, safe to hand to the UI thread.</summary>
public sealed record ProgressUpdate(
    string Title,
    IReadOnlyList<ProgressStep> Steps,
    int Done,
    int Total,
    bool Finished,
    string? Message)
{
    public bool HasProblems => Steps.Any(s => s.Outcome is StepOutcome.Warning or StepOutcome.Failed);
}

/// <summary>
/// Collects step-by-step progress for one phase (pre-flight, post-flight + restore) and publishes
/// snapshots. Warnings and errors logged while a step runs are attached to that step.
/// </summary>
public sealed class ProgressTracker : IDisposable
{
    private readonly object _gate = new();
    private readonly Action<ProgressUpdate> _publish;
    private readonly List<ProgressStep> _steps = new();
    private string _title = "";
    private int _total;
    private int _done;
    private int _current = -1;
    private bool _disposed;

    public ProgressTracker(Action<ProgressUpdate> publish)
    {
        _publish = publish;
        Log.Written += OnLog;
    }

    public void BeginPhase(string title, int total)
    {
        lock (_gate)
        {
            _title = title;
            _total = Math.Max(0, total);
            _done = 0;
            _current = -1;
            _steps.Clear();
        }
        Publish(finished: false, message: null);
    }

    /// <summary>Raise the expected step count (e.g. once the restore list is known).</summary>
    public void AddToTotal(int extra)
    {
        if (extra <= 0) return;
        lock (_gate) _total += extra;
        Publish(finished: false, message: null);
    }

    public void BeginStep(string text)
    {
        lock (_gate)
        {
            CloseCurrent(StepOutcome.Done);
            _steps.Add(new ProgressStep(text, StepOutcome.Running, null));
            _current = _steps.Count - 1;
        }
        Publish(finished: false, message: null);
    }

    public void EndStep(bool failed = false, string? note = null)
    {
        lock (_gate)
        {
            if (_current < 0) return;
            var s = _steps[_current];
            var outcome = failed ? StepOutcome.Failed : s.Outcome == StepOutcome.Running ? StepOutcome.Done : s.Outcome;
            _steps[_current] = s with { Outcome = outcome, Note = note ?? s.Note };
            _current = -1;
            _done++;
        }
        Publish(finished: false, message: null);
    }

    /// <param name="weight">Steps this covers (a skipped group counts for all of its children).</param>
    public void Skip(string text, string? note, int weight = 1)
    {
        lock (_gate)
        {
            CloseCurrent(StepOutcome.Done);
            _steps.Add(new ProgressStep(text, StepOutcome.Skipped, note));
            _done += Math.Max(1, weight);
        }
        Publish(finished: false, message: null);
    }

    public void Finish(string message)
    {
        lock (_gate)
        {
            CloseCurrent(StepOutcome.Done);
            _done = Math.Max(_done, _total);
            _total = Math.Max(_done, _total);
        }
        Publish(finished: true, message: message);
    }

    public bool HasProblems
    {
        get { lock (_gate) return _steps.Any(s => s.Outcome is StepOutcome.Warning or StepOutcome.Failed); }
    }

    private void CloseCurrent(StepOutcome outcome)
    {
        if (_current < 0) return;
        var s = _steps[_current];
        if (s.Outcome == StepOutcome.Running) _steps[_current] = s with { Outcome = outcome };
        _current = -1;
        _done++;
    }

    private void OnLog(LogLevel level, string line)
    {
        if (level < LogLevel.Warn) return;
        bool changed;
        lock (_gate)
        {
            changed = _current >= 0;
            if (!changed) return;
            var s = _steps[_current];
            var outcome = level == LogLevel.Error ? StepOutcome.Failed
                : s.Outcome == StepOutcome.Failed ? StepOutcome.Failed : StepOutcome.Warning;
            _steps[_current] = s with { Outcome = outcome, Note = s.Note ?? MessageOf(line) };
        }
        Publish(finished: false, message: null);
    }

    /// <summary>"HH:mm:ss.fff [WARN ] msg" → "msg"</summary>
    private static string MessageOf(string line)
    {
        var i = line.IndexOf("] ", StringComparison.Ordinal);
        return (i >= 0 ? line[(i + 2)..] : line).Trim();
    }

    private void Publish(bool finished, string? message)
    {
        ProgressUpdate u;
        lock (_gate)
        {
            if (_disposed) return;
            u = new ProgressUpdate(_title, _steps.ToArray(), Math.Min(_done, Math.Max(_total, _done)),
                Math.Max(_total, _done), finished, message);
        }
        try { _publish(u); } catch { /* the UI must never break a session */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Log.Written -= OnLog;
    }

    /// <summary>"stop msedge" → "Stop msedge"</summary>
    public static string Capitalise(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
