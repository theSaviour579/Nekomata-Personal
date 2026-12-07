using Nekomata.Core.State;

namespace Nekomata.Core.Guardian.Preferences;

/// <summary>
/// The Needs-you suppression preferences (A1.1 pilot), on the shared state infrastructure:
/// <list type="bullet">
/// <item>needs-you-keep.json: sources the user asked to keep in Needs you ("stop quietening X"); case-insensitive.</item>
/// <item>needs-you-quietened.json: quietened sources already announced in Done for you; case-insensitive.</item>
/// <item>never-suggest.json: decision-card kinds the user said never to suggest; case-sensitive (kinds are code names).</item>
/// </list>
/// File formats are unchanged (a JSON array of strings, sorted), so older builds, the backup and a restore read them as
/// before. A file that can't be read is kept, quarantined and reported; until it's recovered the store answers with an
/// empty set and refuses to save over it.
/// </summary>
public sealed class NeedsYouPreferencesStore
{
    public const int MaxEntries = 10_000;
    public const int MaxEntryLength = 500;

    private readonly JsonDocumentFile<List<string>> _keepLoud;
    private readonly JsonDocumentFile<List<string>> _quietened;
    private readonly JsonDocumentFile<List<string>> _neverSuggest;

    public NeedsYouPreferencesStore(string stateFolder, IStateFailureSink? sink = null, IStateFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        JsonDocumentFile<List<string>> Document(string id, string name) =>
            new(id, Path.Combine(stateFolder, name), Options, sink, fileSystem, clock);
        _keepLoud = Document(StateRegistrations.NeedsYouKeepLoud, "needs-you-keep.json");
        _quietened = Document(StateRegistrations.NeedsYouQuietenedAnnounced, "needs-you-quietened.json");
        _neverSuggest = Document(StateRegistrations.DecisionCardsNeverSuggest, "never-suggest.json");
    }

    public static JsonStateOptions<List<string>> Options { get; } = new()
    {
        SchemaVersion = 1,
        BareFormatVersion = 1,
        WriteEnvelope = false,
        Validate = ValidateList
    };

    public static string? ValidateList(List<string> values)
    {
        if (values.Count > MaxEntries) return $"More than {MaxEntries} entries.";
        if (values.Any(v => v is null)) return "An entry is null.";
        if (values.Any(v => v.Length > MaxEntryLength)) return $"An entry is longer than {MaxEntryLength} characters.";
        return null;
    }

    /// <summary>Sources kept loud. Empty when the file is missing or unreadable (see <see cref="StateReadResult{T}"/>).</summary>
    public StateSet LoadKeepLoud() => Load(_keepLoud, StringComparer.OrdinalIgnoreCase);

    public StateWriteResult SaveKeepLoud(IEnumerable<string> sources) => _keepLoud.Write(Sorted(sources));

    public StateSet LoadQuietenedAnnounced() => Load(_quietened, StringComparer.OrdinalIgnoreCase);

    public StateWriteResult SaveQuietenedAnnounced(IEnumerable<string> sources) => _quietened.Write(Sorted(sources));

    public StateSet LoadNeverSuggest() => Load(_neverSuggest, StringComparer.Ordinal);

    public StateWriteResult SaveNeverSuggest(IEnumerable<string> kinds) => _neverSuggest.Write(Sorted(kinds));

    // Same order as before A1.1 (OrderBy with the default comparer), so files only change when the contents do.
    private static List<string> Sorted(IEnumerable<string> values) => values.OrderBy(v => v).ToList();

    private static StateSet Load(JsonDocumentFile<List<string>> file, StringComparer comparer)
    {
        var result = file.Read();
        return new StateSet(new HashSet<string>(result.Value ?? [], comparer), result.Status);
    }
}

/// <summary>A loaded set plus how it was loaded. <see cref="Usable"/> is false when the file exists but couldn't be read.</summary>
public sealed record StateSet(HashSet<string> Values, StateReadStatus Status)
{
    public bool Usable => Status is StateReadStatus.Loaded or StateReadStatus.Missing;
}
