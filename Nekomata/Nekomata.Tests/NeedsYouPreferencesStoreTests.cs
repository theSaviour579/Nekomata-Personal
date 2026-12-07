using System.Text.Json;
using Nekomata.Core.Guardian.Preferences;
using Nekomata.Core.State;
using Xunit;

namespace Nekomata.Tests;

/// <summary>A1.1 pilot: the Needs-you suppression preferences keep their existing formats, values and rules.</summary>
public sealed class NeedsYouPreferencesStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nekomata-prefs-tests", Guid.NewGuid().ToString("N"));

    public NeedsYouPreferencesStoreTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string File(string name) => Path.Combine(_folder, name);

    // Shapes as found on the dev PC on 1 Dec 2026 (sanitised): arrays of strings written by the old SaveJson.
    private static string Legacy(params string[] values) => JsonSerializer.Serialize(values.OrderBy(v => v).ToList());

    [Fact]
    public void Absent_files_give_empty_usable_sets()
    {
        var store = new NeedsYouPreferencesStore(_folder);
        foreach (var set in new[] { store.LoadKeepLoud(), store.LoadQuietenedAnnounced(), store.LoadNeverSuggest() })
        {
            Assert.Empty(set.Values);
            Assert.True(set.Usable);
            Assert.Equal(StateReadStatus.Missing, set.Status);
        }
    }

    [Fact]
    public void Existing_files_load_with_their_values_and_comparison_rules()
    {
        System.IO.File.WriteAllText(File("needs-you-quietened.json"), Legacy("Calls", "Email chase", "Monitoring", "Teams"));
        System.IO.File.WriteAllText(File("needs-you-keep.json"), Legacy("Email chase"));
        System.IO.File.WriteAllText(File("never-suggest.json"), Legacy("ReplanAsync"));
        var store = new NeedsYouPreferencesStore(_folder);

        var quiet = store.LoadQuietenedAnnounced();
        Assert.Equal(4, quiet.Values.Count);
        Assert.Contains("teams", quiet.Values); // case-insensitive, as before

        Assert.Contains("EMAIL CHASE", store.LoadKeepLoud().Values);

        var never = store.LoadNeverSuggest().Values;
        Assert.Contains("ReplanAsync", never);
        Assert.DoesNotContain("replanasync", never); // decision kinds stay case-sensitive
    }

    [Fact]
    public void Saving_unchanged_preferences_writes_exactly_the_old_format()
    {
        var expected = Legacy("Teams", "Calls", "Monitoring");
        System.IO.File.WriteAllText(File("needs-you-quietened.json"), expected);
        var store = new NeedsYouPreferencesStore(_folder);
        Assert.True(store.SaveQuietenedAnnounced(store.LoadQuietenedAnnounced().Values).Succeeded);
        Assert.Equal(expected, System.IO.File.ReadAllText(File("needs-you-quietened.json")));
    }

    [Fact]
    public void A_preference_saved_by_the_store_reads_back_the_same()
    {
        var store = new NeedsYouPreferencesStore(_folder);
        Assert.True(store.SaveKeepLoud(["b", "A", "c"]).Succeeded);
        Assert.True(store.SaveNeverSuggest(["OfferKeep"]).Succeeded);
        var again = new NeedsYouPreferencesStore(_folder);
        Assert.Equal(new[] { "A", "b", "c" }, again.LoadKeepLoud().Values.OrderBy(v => v, StringComparer.Ordinal));
        Assert.Equal(new[] { "OfferKeep" }, again.LoadNeverSuggest().Values);
        // Same bytes as the old SaveJson(path, set.OrderBy(s => s).ToList()) would have written.
        Assert.Equal(Legacy("b", "A", "c"), System.IO.File.ReadAllText(File("needs-you-keep.json")));
    }

    [Fact]
    public void A_corrupt_preference_file_is_reported_kept_and_not_overwritten_by_an_empty_list()
    {
        const string broken = """["Teams","Email""";
        System.IO.File.WriteAllText(File("needs-you-quietened.json"), broken);
        var failures = new List<StateFailure>();
        var store = new NeedsYouPreferencesStore(_folder, new StateHealthMonitor(failures.Add));

        var loaded = store.LoadQuietenedAnnounced();
        Assert.False(loaded.Usable);
        Assert.Empty(loaded.Values);
        Assert.Equal(StateWriteStatus.Blocked, store.SaveQuietenedAnnounced([]).Status);
        Assert.Equal(broken, System.IO.File.ReadAllText(File("needs-you-quietened.json")));
        Assert.Contains(failures, f => f.StateId == StateRegistrations.NeedsYouQuietenedAnnounced && f.Kind == StateFailureKind.Corrupt);

        // The other two preferences are unaffected.
        Assert.True(store.SaveNeverSuggest(["OfferKeep"]).Succeeded);
    }

    [Fact]
    public void Implausible_preferences_are_refused()
    {
        var store = new NeedsYouPreferencesStore(_folder);
        Assert.Equal(StateWriteStatus.RejectedInvalid, store.SaveKeepLoud([new string('x', NeedsYouPreferencesStore.MaxEntryLength + 1)]).Status);
        Assert.False(System.IO.File.Exists(File("needs-you-keep.json")));
    }

    [Fact]
    public void The_pilot_files_still_pass_the_backup_policy_unchanged()
    {
        // A1.1 doesn't change backup: the files are still plain top-level *.json the nightly backup copies.
        foreach (var d in StateRegistrations.NeedsYouPreferences())
            Assert.True(Nekomata.Core.GuardianRecords.StateFilePolicy.MayBackUp(d.Location, Legacy("x")));
    }
}
