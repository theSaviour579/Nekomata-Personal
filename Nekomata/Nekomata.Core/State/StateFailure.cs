namespace Nekomata.Core.State;

public enum StateFailureKind
{
    /// <summary>The file isn't valid JSON (or is truncated).</summary>
    Corrupt,
    /// <summary>Valid JSON, but not the expected shape or it failed the domain's validation.</summary>
    Invalid,
    /// <summary>Written by a newer format version than this build understands.</summary>
    UnsupportedVersion,
    /// <summary>The file exists but couldn't be read (locked, permissions, I/O error).</summary>
    Inaccessible,
    /// <summary>A save was refused because the existing file can't be read safely.</summary>
    WriteBlocked,
    /// <summary>A save failed; the previous file was left as it was.</summary>
    WriteFailed,
    /// <summary>State that had been established before has disappeared (A1.2): not treated as a first run.</summary>
    Lost
}

/// <summary>
/// A structured, payload-free description of a state failure. Never carries file contents: only the state's identifier,
/// its file name, a short reason (line and position for JSON errors, exception type for I/O) and a hash of the bytes,
/// so the same unresolved failure can be recognised without repeating it.
/// </summary>
public sealed record StateFailure(
    string StateId,
    string FileName,
    StateFailureKind Kind,
    string Reason,
    string ContentHash,
    string QuarantineCopy,
    DateTimeOffset DetectedAt)
{
    /// <summary>Same state, same kind of problem, same bytes: the same failure.</summary>
    public string DedupKey => $"{StateId}|{Kind}|{ContentHash}";
}

/// <summary>Where state failures go (Job health, Needs you). Implementations must not use the failing store.</summary>
public interface IStateFailureSink
{
    void Report(StateFailure failure);
    void MarkHealthy(string stateId);
}

/// <summary>A sink that does nothing (tests, or a store used before the health monitor exists).</summary>
public sealed class NullStateFailureSink : IStateFailureSink
{
    public static readonly NullStateFailureSink Instance = new();
    public void Report(StateFailure failure) { }
    public void MarkHealthy(string stateId) { }
}

/// <summary>
/// Collects state failures and passes each distinct one on once. The same failure (state, kind, content hash) is not
/// passed on again until the state has been read successfully, so a corrupt file checked every hour raises one Needs-you
/// item, not one an hour. Re-entrant reports (a notification that itself hits a failing store) are recorded but not
/// passed on, so a failure can never notify recursively.
/// </summary>
public sealed class StateHealthMonitor : IStateFailureSink
{
    private readonly object _gate = new();
    private readonly Dictionary<string, StateFailure> _open = new(StringComparer.Ordinal);
    private readonly Action<StateFailure>? _notify;
    private readonly Action<string>? _recovered;
    [ThreadStatic] private static bool t_notifying;

    public StateHealthMonitor(Action<StateFailure>? notify = null, Action<string>? recovered = null)
    {
        _notify = notify;
        _recovered = recovered;
    }

    /// <summary>Failures not yet followed by a successful read, newest first.</summary>
    public IReadOnlyList<StateFailure> OpenFailures
    {
        get { lock (_gate) return _open.Values.OrderByDescending(f => f.DetectedAt).ToList(); }
    }

    private int _notificationsSent;
    public int NotificationsSent => Volatile.Read(ref _notificationsSent);

    public void Report(StateFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        lock (_gate)
        {
            if (_open.ContainsKey(failure.DedupKey)) return;
            _open[failure.DedupKey] = failure;
        }
        if (t_notifying || _notify is null) return;
        try
        {
            t_notifying = true;
            Interlocked.Increment(ref _notificationsSent);
            _notify(failure);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"State failure notification failed ({ex.GetType().Name})."); }
        finally { t_notifying = false; }
    }

    public void MarkHealthy(string stateId)
    {
        bool any;
        lock (_gate)
        {
            var keys = _open.Keys.Where(k => k.StartsWith(stateId + "|", StringComparison.Ordinal)).ToList();
            any = keys.Count > 0;
            foreach (var k in keys) _open.Remove(k);
        }
        if (any) try { _recovered?.Invoke(stateId); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"State recovery notification failed ({ex.GetType().Name})."); }
    }
}
