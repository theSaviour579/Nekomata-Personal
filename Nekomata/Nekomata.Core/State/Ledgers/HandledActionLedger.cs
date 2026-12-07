namespace Nekomata.Core.State.Ledgers;

/// <summary>The legacy on-disk shape of a handled-action ledger: <c>{"Items":{"&lt;id&gt;":"&lt;when&gt;"}}</c>. Ids are case-sensitive.</summary>
public sealed class HandledLedgerDocument
{
    public Dictionary<string, DateTimeOffset> Items { get; set; } = new(StringComparer.Ordinal);
}

public sealed record LedgerSnapshot(LedgerAvailability Availability, IReadOnlyDictionary<string, DateTimeOffset> Items, StateFailure? Failure)
{
    public bool Contains(string id) => Items.ContainsKey(id);
}

/// <summary>
/// The result of claiming ids. <see cref="Claimed"/> holds only ids this call added and committed to disk: those, and
/// only those, may be acted on. Anything else (already handled, or nothing committed) must not be acted on.
/// </summary>
public sealed record LedgerClaim(LedgerAvailability Availability, IReadOnlyList<string> Claimed, StateFailure? Failure)
{
    private HashSet<string>? _set;
    public bool Committed => Availability == LedgerAvailability.Ready;
    public bool IsClaimed(string id) => (_set ??= new HashSet<string>(Claimed, StringComparer.Ordinal)).Contains(id);
}

/// <summary>
/// One feature's "already handled" ledger (A1.2): the ids of emails, tickets, meetings or requests a background feature
/// has acted on, so each is acted on once across restarts and across desktop processes.
/// <list type="bullet">
/// <item><see cref="Claim"/> is an atomic read-modify-write of the latest file: concurrent claims can't overwrite each
/// other, and an id is returned as claimed to exactly one caller. Callers act only on what they claimed, after the claim
/// is on disk (at most once: a crash after claiming skips the action rather than repeating it).</item>
/// <item>An unreadable file is never read as an empty history: it is kept, quarantined and reported, and nothing can be
/// claimed (<see cref="LedgerAvailability.Unavailable"/>) until it is recovered.</item>
/// <item>A missing file is a first use only if the ledger was never established; otherwise it is
/// <see cref="LedgerAvailability.Lost"/>, reported, and nothing can be claimed until the feature records a
/// <see cref="Baseline"/> (everything currently visible marked handled without acting on it).</item>
/// </list>
/// The legacy format and comparer are unchanged. Entries older than the feature's window are dropped whenever the file
/// is written: this is the behaviour every ledger already had before A1.2 (not a new retention policy).
/// </summary>
public sealed class HandledActionLedger
{
    public const int MaxEntries = 100_000;

    private readonly JsonDocumentFile<HandledLedgerDocument> _file;
    private readonly StateEstablishment _establishment;
    private readonly IStateFailureSink _sink;
    private readonly TimeProvider _clock;
    private volatile bool _knownEstablished;

    public HandledActionLedger(string stateId, string stateFolder, string fileName, TimeSpan retention, StateEstablishment establishment,
        IStateFailureSink? sink = null, IStateFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        if (retention <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retention));
        StateId = stateId;
        Retention = retention;
        _establishment = establishment ?? throw new ArgumentNullException(nameof(establishment));
        _sink = sink ?? NullStateFailureSink.Instance;
        _clock = clock ?? TimeProvider.System;
        _file = new(stateId, Path.Combine(stateFolder, fileName), Options, sink, fileSystem, _clock);
    }

    public static JsonStateOptions<HandledLedgerDocument> Options { get; } = new()
    {
        SchemaVersion = 1, BareFormatVersion = 1, WriteEnvelope = false, // legacy format: an older build still reads it
        Validate = d => d.Items is null ? "No items."
            : d.Items.Count > MaxEntries ? $"More than {MaxEntries} entries."
            : d.Items.Keys.Any(string.IsNullOrEmpty) ? "An empty id." : null
    };

    public string StateId { get; }
    public TimeSpan Retention { get; }
    public string FilePath => _file.Path;

    public LedgerSnapshot Load()
    {
        var read = _file.Read();
        if (read.Status == StateReadStatus.Loaded)
        {
            NoteEstablished();
            return new(LedgerAvailability.Ready, read.Value!.Items, null);
        }
        if (read.Status == StateReadStatus.Missing) return Missing();
        return new(LedgerOutcome.From(read.Status), Empty, read.Failure);
    }

    /// <summary>Records <paramref name="ids"/> as handled; returns the ids this call newly committed. Refused when the
    /// ledger is unavailable or lost.</summary>
    public LedgerClaim Claim(IEnumerable<string> ids) => Record(ids, baseline: false);

    /// <summary>
    /// Records <paramref name="ids"/> as handled without the caller acting on them: the first-run seed some features
    /// already used, and the recovery for a lost ledger (re-established from what is visible now, so nothing visible now
    /// is repeated). Refused only when the existing file is unreadable or busy.
    /// </summary>
    public LedgerClaim Baseline(IEnumerable<string> ids) => Record(ids, baseline: true);

    private LedgerClaim Record(IEnumerable<string> ids, bool baseline)
    {
        var wanted = ids.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var establishment = _knownEstablished ? EstablishmentStatus.Established : _establishment.StatusOf(StateId);
        var claimed = new List<string>();
        var refusedAsLost = false;
        var result = _file.Update(current =>
        {
            claimed.Clear();
            refusedAsLost = false;
            if (current is null && !baseline && establishment != EstablishmentStatus.NotEstablished)
            {
                refusedAsLost = true;
                return null;
            }
            var items = new Dictionary<string, DateTimeOffset>(current?.Items ?? new Dictionary<string, DateTimeOffset>(), StringComparer.Ordinal);
            var now = _clock.GetLocalNow();
            foreach (var id in wanted)
                if (items.TryAdd(id, now)) claimed.Add(id);
            // Unchanged behaviour from before A1.2: entries older than the feature's window drop out on every save.
            var cutoff = now - Retention;
            var pruned = items.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
            foreach (var key in pruned) items.Remove(key);
            if (current is not null && claimed.Count == 0 && pruned.Count == 0) return null;
            return new HandledLedgerDocument { Items = items };
        });

        switch (result.Status)
        {
            case StateUpdateStatus.Written or StateUpdateStatus.Unchanged when refusedAsLost:
                return new(LedgerAvailability.Lost, [], ReportLost(establishment));
            case StateUpdateStatus.Written or StateUpdateStatus.Unchanged:
                NoteEstablished();
                return new(LedgerAvailability.Ready, claimed, null);
            case StateUpdateStatus.Busy or StateUpdateStatus.Cancelled:
                return new(LedgerAvailability.Busy, [], null);
            default: // Blocked, RejectedInvalid, Failed: nothing was committed, so nothing is claimed
                return new(LedgerAvailability.Unavailable, [], result.Failure);
        }
    }

    private LedgerSnapshot Missing()
    {
        var establishment = _knownEstablished ? EstablishmentStatus.Established : _establishment.StatusOf(StateId);
        var availability = LedgerOutcome.ForMissing(establishment);
        return availability == LedgerAvailability.FirstUse
            ? new(availability, Empty, null)
            : new(availability, Empty, ReportLost(establishment));
    }

    private StateFailure ReportLost(EstablishmentStatus establishment)
    {
        var failure = LedgerOutcome.LostFailure(StateId, Path.GetFileName(_file.Path), _clock, establishment);
        _sink.Report(failure);
        return failure;
    }

    private void NoteEstablished()
    {
        if (_knownEstablished) return;
        if (_establishment.MarkEstablished(StateId)) _knownEstablished = true;
    }

    private static readonly IReadOnlyDictionary<string, DateTimeOffset> Empty = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
}
