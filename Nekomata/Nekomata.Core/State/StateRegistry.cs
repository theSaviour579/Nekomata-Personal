namespace Nekomata.Core.State;

public enum StateWarningKind
{
    DuplicateIdentifier,
    DuplicateLocation,
    MissingClassification,
    UndeclaredBackup,
    UndeclaredSync,
    InconsistentDescriptor,
    UnregisteredStatePath
}

/// <summary>A registry or coverage finding. Warning mode: reported, never thrown at runtime.</summary>
public sealed record StateWarning(StateWarningKind Kind, string Subject, string Message);

/// <summary>
/// The explicit list of registered state. Registration rejects duplicate identifiers and two descriptors for the same
/// location (ambiguous ownership). <see cref="Validate"/> reports descriptors that are incomplete or contradict
/// themselves; it never throws, so unmigrated or half-classified state can't stop Nekomata starting.
/// </summary>
public sealed class StateRegistry
{
    private readonly List<StateDescriptor> _items = [];
    private readonly Dictionary<string, StateDescriptor> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StateDescriptor> _byLocation = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<StateDescriptor> All => _items;

    public StateRegistry Register(StateDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Id)) throw new ArgumentException("A state descriptor needs an identifier.", nameof(descriptor));
        if (_byId.ContainsKey(descriptor.Id))
            throw new InvalidOperationException($"State '{descriptor.Id}' is already registered.");
        var location = LocationKey(descriptor);
        if (location.Length > 0 && _byLocation.TryGetValue(location, out var other))
            throw new InvalidOperationException($"State '{descriptor.Id}' uses the same location as '{other.Id}'.");
        _items.Add(descriptor);
        _byId[descriptor.Id] = descriptor;
        if (location.Length > 0) _byLocation[location] = descriptor;
        return this;
    }

    public StateDescriptor Get(string id) =>
        _byId.TryGetValue(id, out var d) ? d : throw new KeyNotFoundException($"State '{id}' is not registered.");

    public bool TryGet(string id, out StateDescriptor? descriptor) => _byId.TryGetValue(id, out descriptor);

    /// <summary>The descriptor that owns a location (relative path), if any.</summary>
    public StateDescriptor? FindByLocation(StateStorage storage, string location) =>
        _byLocation.TryGetValue(LocationKey(storage, location), out var d) ? d : null;

    /// <summary>
    /// The descriptor that accounts for a local file (relative to the state folder): an exact JSON-file location, or a
    /// marker family whose pattern matches (A1.2). Null when nothing registered covers it.
    /// </summary>
    public StateDescriptor? FindCovering(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var path = relativePath.Replace('/', '\\').Trim();
        if (FindByLocation(StateStorage.LocalJsonFile, path) is { } exact) return exact;
        return _items.FirstOrDefault(d => d.Storage == StateStorage.LocalMarkerFiles && PatternMatches(d.Location, path));
    }

    public static bool PatternMatches(string pattern, string path) =>
        System.Text.RegularExpressions.Regex.IsMatch(path.Replace('/', '\\'),
            "^" + System.Text.RegularExpressions.Regex.Escape(pattern.Replace('/', '\\')).Replace("\\*", ".+") + "$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public IReadOnlyList<StateWarning> Validate() => _items.SelectMany(ValidateDescriptor).ToList();

    public static IEnumerable<StateWarning> ValidateDescriptor(StateDescriptor d)
    {
        if (string.IsNullOrWhiteSpace(d.Domain))
            yield return new(StateWarningKind.MissingClassification, d.Id, "No owning domain.");
        if (d.Category == StateCategory.Unclassified)
            yield return new(StateWarningKind.MissingClassification, d.Id, "No state category.");
        if (d.Sensitivity == StateSensitivity.Unclassified)
            yield return new(StateWarningKind.MissingClassification, d.Id, "No sensitivity classification.");
        if (d.Ownership == StateOwnership.Unclassified)
            yield return new(StateWarningKind.MissingClassification, d.Id, "Not marked Work or Personal.");
        if (d.Backup == StateBackupEligibility.Undeclared)
            yield return new(StateWarningKind.UndeclaredBackup, d.Id, "Backup eligibility is not declared.");
        if (d.Sync == StateSyncEligibility.Undeclared)
            yield return new(StateWarningKind.UndeclaredSync, d.Id, "Synchronisation eligibility is not declared.");
        if (d.SchemaVersion < 1)
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "Schema version must be 1 or higher.");
        if (d.Storage is StateStorage.LocalJsonFile or StateStorage.LocalFolder or StateStorage.LocalMarkerFiles && !IsSafeRelativeLocation(d.Location))
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "A local location must be a plain relative path.");
        if (d.Storage == StateStorage.LocalJsonFile && !d.Location.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "A JSON file location must end in .json.");
        var secret = d.Category == StateCategory.CredentialsAndSecrets || d.Sensitivity == StateSensitivity.Secret;
        if (secret && d.Backup == StateBackupEligibility.Eligible)
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "Credentials and secrets must never be backup-eligible.");
        if (secret && d.Sync is StateSyncEligibility.WebReadOnly or StateSyncEligibility.WebTwoWay)
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "Credentials and secrets must never be synchronised.");
        if (d.Ownership == StateOwnership.Personal && d.Sync is StateSyncEligibility.WebReadOnly or StateSyncEligibility.WebTwoWay)
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "Personal state must not be shared with the Work web app.");
        if (d.Sensitivity == StateSensitivity.HrConfidential && d.Sync == StateSyncEligibility.WebTwoWay)
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "HR-confidential state must not be web-editable.");
        if (d.Recoverability == StateRecoverability.FromBackup && d.Backup != StateBackupEligibility.Eligible)
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "Recoverable from backup, but not backup-eligible.");
        if (d.Storage == StateStorage.LocalMarkerFiles && (!d.Location.Contains('*') || d.CorruptionPolicy != StateCorruptionPolicy.ExistenceOnly))
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "A marker family needs a pattern location and the existence-only policy.");
        if (d.Storage == StateStorage.LocalJsonFile && d.CorruptionPolicy == StateCorruptionPolicy.Undeclared)
            yield return new(StateWarningKind.InconsistentDescriptor, d.Id, "No corruption policy for a local JSON file.");
    }

    private static bool IsSafeRelativeLocation(string location) =>
        !string.IsNullOrWhiteSpace(location) && !Path.IsPathRooted(location) &&
        !location.Split('/', '\\').Any(part => part is "" or "." or "..");

    private static string LocationKey(StateDescriptor d) => LocationKey(d.Storage, d.Location);

    private static string LocationKey(StateStorage storage, string location) =>
        string.IsNullOrWhiteSpace(location) ? "" : $"{storage}:{location.Replace('/', '\\').Trim()}";
}
