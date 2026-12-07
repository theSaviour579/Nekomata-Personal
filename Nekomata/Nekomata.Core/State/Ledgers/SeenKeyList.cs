namespace Nekomata.Core.State.Ledgers;

public sealed record SeenSnapshot(LedgerAvailability Availability, IReadOnlyList<string> Keys, StateFailure? Failure)
{
    private HashSet<string>? _set;
    public bool Contains(string key) => (_set ??= new HashSet<string>(Keys, StringComparer.Ordinal)).Contains(key);

    /// <summary>A working copy in the legacy shape (a HashSet in insertion order), for consumers that check and add as they go.</summary>
    public HashSet<string> ToHashSet() => new(Keys, StringComparer.Ordinal);
}

public sealed record SeenUpdate(LedgerAvailability Availability, IReadOnlyList<string> Added, IReadOnlyList<string> Keys, StateFailure? Failure)
{
    public bool Committed => Availability == LedgerAvailability.Ready;
}

/// <summary>
/// A capped "already seen" list (A1.2): the keys of messages, invites or captures a feature has already processed, newest
/// last, at most <see cref="Capacity"/> of them. Same file format (a bare JSON array) and the same trimming as before
/// (<c>TakeLast(capacity)</c> of the set in insertion order; ordinal comparison).
/// <see cref="Add"/> is an atomic read-modify-write: it merges into the latest file, so two processes or two timers adding
/// at once both keep their keys (before A1.2 the last save replaced the whole list). An unreadable list is never treated
/// as empty; a missing list that had been established is reported as lost. What a feature does then is its own policy.
/// </summary>
public sealed class SeenKeyList
{
    private readonly JsonDocumentFile<List<string>> _file;
    private readonly StateEstablishment _establishment;
    private readonly IStateFailureSink _sink;
    private readonly TimeProvider _clock;
    private volatile bool _knownEstablished;

    public SeenKeyList(string stateId, string stateFolder, string fileName, int capacity, StateEstablishment establishment,
        IStateFailureSink? sink = null, IStateFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        StateId = stateId;
        Capacity = capacity;
        _establishment = establishment ?? throw new ArgumentNullException(nameof(establishment));
        _sink = sink ?? NullStateFailureSink.Instance;
        _clock = clock ?? TimeProvider.System;
        _file = new(stateId, Path.Combine(stateFolder, fileName), new JsonStateOptions<List<string>>
        {
            SchemaVersion = 1, BareFormatVersion = 1, WriteEnvelope = false,
            // Generous: older builds may have saved more than today's cap; nothing valid is rejected on read.
            Validate = l => l.Any(k => k is null) ? "A null key." : l.Count > 1_000_000 ? "Too many keys." : null
        }, sink, fileSystem, _clock);
    }

    public string StateId { get; }
    public int Capacity { get; }
    public string FilePath => _file.Path;

    public SeenSnapshot Load()
    {
        var read = _file.Read();
        switch (read.Status)
        {
            case StateReadStatus.Loaded:
                NoteEstablished();
                return new(LedgerAvailability.Ready, Distinct(read.Value!), null);
            case StateReadStatus.Missing:
                var establishment = _knownEstablished ? EstablishmentStatus.Established : _establishment.StatusOf(StateId);
                var availability = LedgerOutcome.ForMissing(establishment);
                return availability == LedgerAvailability.FirstUse
                    ? new(availability, [], null)
                    : new(availability, [], Report(LedgerOutcome.LostFailure(StateId, Path.GetFileName(_file.Path), _clock, establishment)));
            default:
                return new(LedgerOutcome.From(read.Status), [], read.Failure);
        }
    }

    /// <summary>
    /// Merges <paramref name="keys"/> into the latest list and commits it, trimmed to <see cref="Capacity"/>. Returns the
    /// keys this call newly added. Works on a missing file too (first use, or re-establishing a lost list); refused only
    /// when the existing file is unreadable or busy.
    /// </summary>
    public SeenUpdate Add(IEnumerable<string> keys)
    {
        var wanted = keys.Where(k => k is not null).ToList();
        var added = new List<string>();
        List<string> final = [];
        var result = _file.Update(current =>
        {
            added.Clear();
            var set = new HashSet<string>(current ?? [], StringComparer.Ordinal);
            foreach (var key in wanted)
                if (set.Add(key)) added.Add(key);
            var trimmed = set.Count > Capacity;
            final = set.TakeLast(Capacity).ToList();
            return current is not null && added.Count == 0 && !trimmed ? null : final;
        });
        switch (result.Status)
        {
            case StateUpdateStatus.Written or StateUpdateStatus.Unchanged:
                NoteEstablished();
                return new(LedgerAvailability.Ready, added, result.Status == StateUpdateStatus.Written ? final : Distinct(result.Value ?? []), null);
            case StateUpdateStatus.Busy or StateUpdateStatus.Cancelled:
                return new(LedgerAvailability.Busy, [], [], null);
            default:
                return new(LedgerAvailability.Unavailable, [], [], result.Failure);
        }
    }

    private StateFailure Report(StateFailure failure) { _sink.Report(failure); return failure; }

    private static List<string> Distinct(List<string> keys) => new HashSet<string>(keys, StringComparer.Ordinal).ToList();

    private void NoteEstablished()
    {
        if (_knownEstablished) return;
        if (_establishment.MarkEstablished(StateId)) _knownEstablished = true;
    }
}
