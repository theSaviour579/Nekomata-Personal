using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nekomata.Core.GuardianRecords;

/// <summary>
/// Which of Guardian's local JSON files (in %LOCALAPPDATA%\Nekomata) may leave this PC - the nightly backup to the
/// database and the web sync - and which database copies may be written back by a restore or a web pull. Credentials
/// never move either way: a file whose name or contents look like a sign-in token, secret, key or password is refused,
/// whichever feature wrote it. Fail-closed: a name that isn't a plain *.json file name is refused too.
/// Pure (apart from listing the folder it's given), so it's tested.
/// </summary>
public static partial class StateFilePolicy
{
    /// <summary>Files larger than this are never copied to the database.</summary>
    public const long MaxBytes = 4_000_000;

    /// <summary>Seen-lists and caches rebuild themselves; no point carrying them.</summary>
    public static readonly IReadOnlySet<string> Rebuildable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "capture-seen.json", "approvals-seen.json", "invites-seen.json", "renewals-seen.json", "teams-seen.json", "teams-updates.json",
        "resolved-attention-keys.json", "heads-up.json", "morning-preflight.json", "next-action.json"
    };

    /// <summary>Credential files known by name (also caught by the name and content rules below).</summary>
    public static readonly IReadOnlySet<string> KnownCredentialFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "spotify-token.json"
    };

    /// <summary>True for a plain file name ending .json: no folders, no "..", nothing Windows would refuse.</summary>
    public static bool IsPlainJsonName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        fileName == Path.GetFileName(fileName) &&
        !fileName.Contains("..", StringComparison.Ordinal) &&
        fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        fileName.IndexOfAny(['/', '\\', ':']) < 0;

    /// <summary>True when the file's name says it holds a credential (token, secret, password, key, cookie, session...).</summary>
    public static bool IsCredentialName(string? fileName)
    {
        var name = Path.GetFileName(fileName ?? "");
        return KnownCredentialFiles.Contains(name) || CredentialName().IsMatch(Path.GetFileNameWithoutExtension(name));
    }

    /// <summary>
    /// True when the JSON has a property named like a credential (access_token, refreshToken, client_secret, password,
    /// api_key, connection string...) anywhere in it. Text that isn't valid JSON is checked for the same names in quotes.
    /// </summary>
    public static bool ContainsCredential(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        try
        {
            using var document = JsonDocument.Parse(content);
            return HasCredentialProperty(document.RootElement);
        }
        catch (JsonException)
        {
            return QuotedCredentialProperty().IsMatch(content);
        }
    }

    private static bool HasCredentialProperty(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    if (CredentialProperty().IsMatch(property.Name) || HasCredentialProperty(property.Value)) return true;
                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (HasCredentialProperty(item)) return true;
                return false;
            default:
                return false;
        }
    }

    /// <summary>May this file be copied to the database (nightly backup, "back up Guardian")?</summary>
    public static bool MayBackUp(string? fileName, string? content) =>
        IsPlainJsonName(fileName) && !Rebuildable.Contains(fileName!) && !IsCredentialName(fileName) &&
        !string.IsNullOrEmpty(content) && content.Length < MaxBytes && !ContainsCredential(content);

    /// <summary>May this database copy be written back to this PC ("restore Guardian data", a web pull)?</summary>
    public static bool MayRestore(string? fileName, string? content) =>
        IsPlainJsonName(fileName) && !IsCredentialName(fileName) && !string.IsNullOrEmpty(content) && !ContainsCredential(content);

    /// <summary>
    /// The files in <paramref name="folder"/> (top level only) that are candidates for the backup by name and size. Each
    /// file's contents must still pass <see cref="MayBackUp"/> when it's read.
    /// </summary>
    public static IReadOnlyList<FileInfo> BackupCandidates(string folder) =>
        Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("*.json")
                .Where(f => IsPlainJsonName(f.Name) && !Rebuildable.Contains(f.Name) && !IsCredentialName(f.Name) && f.Length > 0 && f.Length < MaxBytes)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];

    [GeneratedRegex(@"(^|[-_.\s])(token|tokens|secret|secrets|credential|credentials|creds|password|passwords|passwd|apikey|api-key|api_key|msal|cookie|cookies|session|sessions|private-key|keyring|keychain|oauth|auth)($|[-_.\s])", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialName();

    [GeneratedRegex(@"^(access[-_]?token|refresh[-_]?token|id[-_]?token|bearer[-_]?token|auth[-_]?token|client[-_]?secret|secret|password|passwd|pwd|api[-_]?key|private[-_]?key|connection[-_]?string)$", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialProperty();

    [GeneratedRegex(@"""(access[-_]?token|refresh[-_]?token|id[-_]?token|client[-_]?secret|password|api[-_]?key|private[-_]?key|connection[-_]?string)""\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex QuotedCredentialProperty();
}
