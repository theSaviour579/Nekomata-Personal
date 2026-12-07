using System.Text.RegularExpressions;

namespace Nekomata.Core.State;

/// <summary>
/// Registry coverage in warning mode (A1.1). Compares state actually seen (file names in the state folder, or file-name
/// literals found in the source) with the registry and with the A1.0 state register, and reports what isn't accounted
/// for. It never throws and never blocks start-up; enforcement is staged (see docs/architecture/a1-1).
/// </summary>
public static partial class StateCoverage
{
    /// <summary>
    /// Local state names not covered by a registered descriptor nor by a known (A1.0-inventoried) pattern. Patterns use
    /// <c>*</c> for a generated part (a date, a name or a hash), as produced by <see cref="ToPattern"/>.
    /// </summary>
    public static IReadOnlyList<StateWarning> UnregisteredLocalFiles(StateRegistry registry, IEnumerable<string> observedRelativePaths,
        IEnumerable<string> knownUnmigratedPatterns)
    {
        var patterns = knownUnmigratedPatterns.Select(ToPattern).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // A pattern that is nothing but a generated part ("{name}.json") would match every file: it only matches itself.
        var known = patterns.Where(p => !IsWildcardOnly(p)).Select(PatternRegex).ToList();
        var exact = new HashSet<string>(patterns, StringComparer.OrdinalIgnoreCase);
        var warnings = new List<StateWarning>();
        foreach (var path in observedRelativePaths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (registry.FindCovering(path) is not null) continue;
            if (exact.Contains(ToPattern(path))) continue;
            if (known.Any(r => r.IsMatch(path))) continue;
            warnings.Add(new(StateWarningKind.UnregisteredStatePath, path, "State file not in the registry or the A1.0 state register."));
        }
        return warnings;
    }

    /// <summary>Registered local files whose location doesn't appear among the known (A1.0) state names.</summary>
    public static IReadOnlyList<StateWarning> RegisteredButNotInventoried(StateRegistry registry, IEnumerable<string> knownPatterns)
    {
        var patterns = knownPatterns.Select(ToPattern).ToList();
        var known = patterns.Where(p => !IsWildcardOnly(p)).Select(PatternRegex).ToList();
        return registry.All.Where(d => d.Storage is StateStorage.LocalJsonFile or StateStorage.LocalMarkerFiles &&
                                       d.RegisterEntry != StateDescriptor.IntroducedAfterA10 &&
                                       !patterns.Contains(ToPattern(d.RegisterEntry ?? d.Location), StringComparer.OrdinalIgnoreCase) &&
                                       !known.Any(r => r.IsMatch(d.RegisterEntry ?? d.Location)))
            .Select(d => new StateWarning(StateWarningKind.InconsistentDescriptor, d.Id, $"{d.Location} isn't in the A1.0 state register."))
            .ToList();
    }

    private static bool IsWildcardOnly(string pattern) => Path.GetFileNameWithoutExtension(pattern).Trim('*').Length == 0;

    /// <summary>Turns an A1.0 register name or a source literal ("reconciliation-{DateTime.Today:yyyy-MM-dd}.json") into a pattern ("reconciliation-*.json").</summary>
    public static string ToPattern(string name) => Interpolation().Replace(name.Trim(), "*");

    private static Regex PatternRegex(string pattern) =>
        new("^" + Regex.Escape(ToPattern(pattern)).Replace("\\*", ".+") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex Interpolation();
}
