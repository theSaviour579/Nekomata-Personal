namespace Nekomata.Core.State.Ledgers;

public sealed record ResolvedAttentionSnapshot(LedgerAvailability Availability, Dictionary<string, DateTimeOffset> Keys, StateFailure? Failure);

/// <summary>
/// Needs-you resolution evidence (<c>resolved-attention-keys.json</c>, A1.2): attention keys the user resolved or dismissed,
/// so the same item isn't raised again for 30 days. Notification suppression only; no external action depends on it.
/// Same bare-object format as before; keys compare case-insensitively (as before). Recording is an atomic merge into the
/// latest file. Two keys differing only in case are merged keeping the later time (before A1.2 such a file failed to load
/// and was silently treated as empty). Entries older than 30 days drop out on save, as they always have.
/// </summary>
public sealed class ResolvedAttentionStore
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private readonly JsonDocumentFile<Dictionary<string, DateTimeOffset>> _file;
    private readonly StateEstablishment _establishment;
    private readonly IStateFailureSink _sink;
    private readonly TimeProvider _clock;
    private volatile bool _knownEstablished;

    public ResolvedAttentionStore(string stateId, string stateFolder, StateEstablishment establishment, IStateFailureSink? sink = null,
        IStateFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        StateId = stateId;
        _establishment = establishment ?? throw new ArgumentNullException(nameof(establishment));
        _sink = sink ?? NullStateFailureSink.Instance;
        _clock = clock ?? TimeProvider.System;
        _file = new(stateId, Path.Combine(stateFolder, "resolved-attention-keys.json"), new JsonStateOptions<Dictionary<string, DateTimeOffset>>
        {
            SchemaVersion = 1, BareFormatVersion = 1, WriteEnvelope = false,
            Validate = d => d.Count > 200_000 ? "Too many keys." : null
        }, sink, fileSystem, _clock);
    }

    public string StateId { get; }
    public string FilePath => _file.Path;

    public ResolvedAttentionSnapshot Load()
    {
        var read = _file.Read();
        switch (read.Status)
        {
            case StateReadStatus.Loaded:
                NoteEstablished();
                return new(LedgerAvailability.Ready, Retained(read.Value!), null);
            case StateReadStatus.Missing:
                var establishment = _knownEstablished ? EstablishmentStatus.Established : _establishment.StatusOf(StateId);
                var availability = LedgerOutcome.ForMissing(establishment);
                StateFailure? lost = null;
                if (availability == LedgerAvailability.Lost)
                {
                    lost = LedgerOutcome.LostFailure(StateId, Path.GetFileName(_file.Path), _clock, establishment);
                    _sink.Report(lost);
                }
                return new(availability, NewMap(), lost);
            default:
                return new(LedgerOutcome.From(read.Status), NewMap(), read.Failure);
        }
    }

    /// <summary>Merges one resolution into the latest file. Refused (nothing written) when the file is unreadable or busy.</summary>
    public LedgerAvailability Record(string key, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(key)) return LedgerAvailability.Ready;
        var result = _file.Update(current =>
        {
            var map = Retained(current ?? new Dictionary<string, DateTimeOffset>());
            map[key] = map.TryGetValue(key, out var was) && was > at ? was : at;
            return map;
        });
        if (result.Succeeded) { NoteEstablished(); return LedgerAvailability.Ready; }
        return result.Status is StateUpdateStatus.Busy or StateUpdateStatus.Cancelled ? LedgerAvailability.Busy : LedgerAvailability.Unavailable;
    }

    private Dictionary<string, DateTimeOffset> Retained(Dictionary<string, DateTimeOffset> raw)
    {
        var cutoff = _clock.GetLocalNow() - Retention;
        var map = NewMap();
        foreach (var (key, at) in raw)
        {
            if (at <= cutoff) continue;
            if (!map.TryGetValue(key, out var was) || at > was) map[key] = at;
        }
        return map;
    }

    private static Dictionary<string, DateTimeOffset> NewMap() => new(StringComparer.OrdinalIgnoreCase);

    private void NoteEstablished()
    {
        if (_knownEstablished) return;
        if (_establishment.MarkEstablished(StateId)) _knownEstablished = true;
    }
}
