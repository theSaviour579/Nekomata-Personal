using System.Text.Json;
using System.Text.RegularExpressions;
using Nekomata.Core.State;
using Xunit;

namespace Nekomata.Tests;

/// <summary>A1.1: the state registry, and registry coverage in warning mode against the A1.0 state register.</summary>
public sealed partial class StateRegistryTests
{
    private static StateDescriptor Valid(string id = "x.prefs", string location = "x.json") => new(
        id, "Test", StateStorage.LocalJsonFile, location, 1, StateCategory.UserPreferences, StateSensitivity.Internal,
        StateOwnership.Work, StateBackupEligibility.Eligible, StateSyncEligibility.None, StateRecoverability.FromBackup,
        StateCorruptionPolicy.QuarantineAndBlock);

    [Fact]
    public void Duplicate_identifiers_and_locations_are_rejected()
    {
        var registry = new StateRegistry().Register(Valid());
        Assert.Throws<InvalidOperationException>(() => registry.Register(Valid(location: "other.json")));
        Assert.Throws<InvalidOperationException>(() => registry.Register(Valid(id: "y.prefs", location: "X.JSON")));
        Assert.Single(registry.All);
    }

    [Fact]
    public void The_default_registry_is_complete_and_consistent()
    {
        var registry = StateRegistrations.CreateDefault();
        Assert.Equal(21, registry.All.Count); // 3 A1.1 preferences + IT expenditure added suppliers + 11 A1.2 handled-state items + 6 A1.2 marker families
        Assert.Empty(registry.Validate());
        Assert.NotNull(registry.FindByLocation(StateStorage.LocalJsonFile, "NEEDS-YOU-KEEP.json"));
        Assert.Equal(StateRegistrations.LedgerPreparedReplies, registry.FindCovering("prepared-replies.json")?.Id);
        Assert.Equal(StateRegistrations.MarkerMorningBriefing, registry.FindCovering("morning-briefing-2026-12-01.done")?.Id);
        Assert.Null(registry.FindCovering("morning-briefing-.done"));     // the generated part can't be empty
        Assert.Null(registry.FindCovering("other-2026-12-01.done"));
    }

    [Fact]
    public void Incomplete_or_contradictory_descriptors_are_warned_about_not_thrown()
    {
        var warnings = StateRegistry.ValidateDescriptor(Valid() with
        {
            Category = StateCategory.CredentialsAndSecrets, Sensitivity = StateSensitivity.Unclassified,
            Backup = StateBackupEligibility.Eligible, Sync = StateSyncEligibility.Undeclared, Location = "..\\escape.json"
        }).Select(w => w.Kind).ToList();
        Assert.Contains(StateWarningKind.MissingClassification, warnings);
        Assert.Contains(StateWarningKind.UndeclaredSync, warnings);
        Assert.Contains(StateWarningKind.InconsistentDescriptor, warnings);

        Assert.Contains(StateRegistry.ValidateDescriptor(Valid() with { Backup = StateBackupEligibility.Undeclared }), w => w.Kind == StateWarningKind.UndeclaredBackup);
        Assert.Contains(StateRegistry.ValidateDescriptor(Valid() with { Sensitivity = StateSensitivity.HrConfidential, Sync = StateSyncEligibility.WebTwoWay }),
            w => w.Kind == StateWarningKind.InconsistentDescriptor);
        Assert.Contains(StateRegistry.ValidateDescriptor(Valid() with { Ownership = StateOwnership.Personal, Sync = StateSyncEligibility.WebReadOnly }),
            w => w.Kind == StateWarningKind.InconsistentDescriptor);
    }

    [Fact]
    public void Unregistered_state_paths_are_warnings_and_known_patterns_are_accepted()
    {
        var registry = StateRegistrations.CreateDefault();
        var warnings = StateCoverage.UnregisteredLocalFiles(registry,
            ["needs-you-keep.json", "duties.json", "reconciliation-2026-09-04.json", "surprise.json"],
            ["duties.json", "reconciliation-{DateTime.Today:yyyy-MM-dd}.json"]);
        var w = Assert.Single(warnings);
        Assert.Equal((StateWarningKind.UnregisteredStatePath, "surprise.json"), (w.Kind, w.Subject));
    }

    [Fact]
    public void Registered_state_matches_the_A1_0_state_register()
    {
        var register = LoadRegister();
        var names = register.Select(r => r.Name).ToList();
        Assert.Empty(StateCoverage.RegisteredButNotInventoried(StateRegistrations.CreateDefault(), names));
        foreach (var d in StateRegistrations.NeedsYouPreferences())
        {
            var item = Assert.Single(register, r => r.Name == d.Location);
            Assert.Equal("User preferences", item.Category);
            Assert.StartsWith("Backed up", item.Backup, StringComparison.Ordinal); // A1.1 keeps today's backup behaviour
        }
        // A1.2: each handled-state item matches its A1.0 classification, and its backup eligibility is today's (D7: unchanged).
        foreach (var d in StateRegistrations.HandledState().Concat(StateRegistrations.MarkerFamilies()))
        {
            if (d.RegisterEntry == StateDescriptor.IntroducedAfterA10) continue;
            var entry = d.RegisterEntry ?? d.Location;
            var item = Assert.Single(register, r => r.Name.Equals(entry, StringComparison.OrdinalIgnoreCase) ||
                                                    (!entry.Contains('{') && StateCoverage.ToPattern(r.Name).Equals(entry, StringComparison.OrdinalIgnoreCase)));
            Assert.Equal("Transient execution", item.Category);
            Assert.Equal(item.Backup.StartsWith("Backed up", StringComparison.Ordinal), d.Backup == StateBackupEligibility.Eligible);
        }
    }

    /// <summary>
    /// A1.2: enforced. Every state file name written as a literal in the source must be covered by the typed registry or
    /// by the approved A1.0 register (no second inventory). A new literal in neither fails with the file it's in and what
    /// to do. Production start-up is unaffected (the live-folder check stays warning-only).
    /// </summary>
    [Fact]
    public void File_names_in_the_source_are_covered_by_the_registry_or_the_register()
    {
        var root = RepositoryRoot();
        var register = LoadRegister().Select(r => r.Name).ToList();
        var literals = Directory.EnumerateFiles(Path.Combine(root, "Nekomata"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !p.Contains("Nekomata.Tests", StringComparison.Ordinal))
            .SelectMany(p => StateLiteral().Matches(File.ReadAllText(p)).Select(m => (Literal: m.Groups[1].Value, Source: Path.GetRelativePath(root, p))))
            .Where(x => !IsExtensionOnly(x.Literal))
            .GroupBy(x => x.Literal, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Source).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);
        Assert.True(literals.Count > 50, "The source scan found too few state names; the scan itself is probably broken.");

        var uncovered = StateCoverage.UnregisteredLocalFiles(StateRegistrations.CreateDefault(), literals.Keys, register.Concat(NotState));
        var report = string.Join(Environment.NewLine, uncovered.Select(w =>
            $"  \"{w.Subject}\" in {string.Join(", ", literals[w.Subject])}: register it in Nekomata.Core/State/StateRegistrations.cs " +
            "(typed state) or add it to docs/architecture/a1-0/state-register.json (not yet migrated), or to NotState here if it isn't state."));
        Assert.True(uncovered.Count == 0, $"State file names not covered by the registry or the A1.0 register:{Environment.NewLine}{report}");
    }

    [Fact]
    public void The_coverage_check_reports_a_new_literal_with_its_source()
    {
        var warnings = StateCoverage.UnregisteredLocalFiles(StateRegistrations.CreateDefault(),
            ["brand-new-ledger.json", "prepared-replies.json", "day-review-2027-01-04.done", "duties.json"], ["duties.json"]);
        var w = Assert.Single(warnings);
        Assert.Equal("brand-new-ledger.json", w.Subject);
    }

    // A literal that is only an extension (".json"), e.g. a file-type filter, names no state.
    private static bool IsExtensionOnly(string literal) => literal.StartsWith('.') && literal.IndexOf('.', 1) < 0;

    // Literals A1.0 recorded as not being state (docx package parts, API paths, configuration and sentinels).
    private static readonly string[] NotState = ["document.xml", "styles.xml", "summary.json", "events.json", "appsettings.json", "secrets.json", "desktop-appsettings-not-found.json"];

    [GeneratedRegex(@"""([A-Za-z0-9_\-\{\}:\.\(\) ]*\.(?:json|jsonl|txt|done|log))""")]
    private static partial Regex StateLiteral();

    private sealed record RegisterItem(string Name, string Category, string Backup);

    private static List<RegisterItem> LoadRegister()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "architecture", "a1-0", "state-register.json")));
        return json.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => new RegisterItem(i.GetProperty("name").GetString()!, i.GetProperty("category").GetString()!, i.GetProperty("backup_current").GetString()!))
            .ToList();
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "docs", "architecture", "a1-0", "state-register.json"))) return dir.FullName;
        Assert.Skip("The A1.0 state register isn't available next to this build (not a repository checkout).");
        return "";
    }
}
