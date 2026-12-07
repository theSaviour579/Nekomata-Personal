namespace Nekomata.Core.State;

/// <summary>Whether a piece of state has been written successfully before.</summary>
public enum EstablishmentStatus
{
    /// <summary>Never recorded: a missing file is a genuine first use.</summary>
    NotEstablished,
    /// <summary>Recorded earlier: a missing file means the state was lost, not that this is a first run.</summary>
    Established,
    /// <summary>The record itself can't be read, so a missing file can't be told apart from a lost one (treat as lost).</summary>
    Unknown
}

/// <summary>
/// A1.2: remembers which state items have been established (successfully read or written at least once), so a store can
/// tell a first run from the unexpected disappearance of state it relied on. Kept in <c>state-meta\established.json</c>
/// (a subfolder, so today's top-level-only state backup and web sync don't pick it up: global backup behaviour is
/// unchanged). It records only state identifiers and the time each was first seen - no content.
/// </summary>
public sealed class StateEstablishment
{
    public const string StateId = "state-meta.established";
    public const string RelativePath = "state-meta\\established.json";

    private readonly JsonDocumentFile<Dictionary<string, DateTimeOffset>> _file;
    private readonly TimeProvider _clock;

    public StateEstablishment(string stateFolder, IStateFailureSink? sink = null, IStateFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _file = new(StateId, Path.Combine(stateFolder, RelativePath.Replace('\\', Path.DirectorySeparatorChar)), new JsonStateOptions<Dictionary<string, DateTimeOffset>>
        {
            SchemaVersion = 1, BareFormatVersion = 1, WriteEnvelope = true,
            Validate = d => d.Keys.Any(string.IsNullOrWhiteSpace) ? "An empty state identifier." : null
        }, sink, fileSystem, _clock);
    }

    public string FilePath => _file.Path;

    public EstablishmentStatus StatusOf(string stateId)
    {
        var read = _file.Read();
        return read.Status switch
        {
            StateReadStatus.Loaded => read.Value!.ContainsKey(stateId) ? EstablishmentStatus.Established : EstablishmentStatus.NotEstablished,
            StateReadStatus.Missing => EstablishmentStatus.NotEstablished,
            _ => EstablishmentStatus.Unknown
        };
    }

    /// <summary>Records <paramref name="stateId"/> as established (idempotent). False if the record couldn't be updated.</summary>
    public bool MarkEstablished(string stateId)
    {
        var result = _file.Update(current =>
        {
            var map = current is null ? new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal) : new Dictionary<string, DateTimeOffset>(current, StringComparer.Ordinal);
            if (map.ContainsKey(stateId)) return null;
            map[stateId] = _clock.GetUtcNow();
            return map;
        });
        return result.Succeeded;
    }
}
