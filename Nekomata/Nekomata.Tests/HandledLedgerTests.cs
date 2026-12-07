using System.Collections.Concurrent;
using System.Text.Json;
using Nekomata.Core.GuardianRecords;
using Nekomata.Core.State;
using Nekomata.Core.State.Ledgers;
using Xunit;

namespace Nekomata.Tests;

/// <summary>
/// A1.2: handled-action ledgers, seen-lists, resolution evidence and markers. Every test works in its own temporary
/// folder with simulated actions and injected faults; nothing touches live state or performs a real external action.
/// </summary>
public sealed class HandledLedgerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nekomata-ledger-tests", Guid.NewGuid().ToString("N"));
    private readonly RecordingSink _sink = new();

    public HandledLedgerTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string LedgerFile => Path.Combine(_folder, "prepared-replies.json");

    private HandledActionLedger Ledger(IStateFileSystem? fs = null, TimeProvider? clock = null, int days = 60) =>
        new(StateRegistrations.LedgerPreparedReplies, _folder, "prepared-replies.json", TimeSpan.FromDays(days),
            new StateEstablishment(_folder, _sink, null, clock), _sink, fs, clock);

    private SeenKeyList Seen(int capacity = 2000, IStateFileSystem? fs = null) =>
        new(StateRegistrations.SeenCapture, _folder, "capture-seen.json", capacity, new StateEstablishment(_folder, _sink), _sink, fs);

    /// <summary>Exactly what the pre-A1.2 desktop wrote (MainViewModel.SaveLedger: JsonSerializer defaults).</summary>
    private static string LegacyLedger(params (string Id, DateTimeOffset At)[] items) =>
        JsonSerializer.Serialize(new { Items = items.ToDictionary(i => i.Id, i => i.At) });

    // ---- legacy formats and preservation ----

    [Fact]
    public void A_legacy_ledger_loads_and_keeps_its_entries_and_format_when_claimed()
    {
        var at = DateTimeOffset.Now.AddDays(-1);
        File.WriteAllText(LedgerFile, LegacyLedger(("101", at), ("102", at)));
        var ledger = Ledger();

        var snapshot = ledger.Load();
        Assert.Equal(LedgerAvailability.Ready, snapshot.Availability);
        Assert.True(snapshot.Contains("101") && snapshot.Contains("102"));
        Assert.False(snapshot.Contains("101 ")); // ids stay ordinal, as before

        var claim = ledger.Claim(["103"]);
        Assert.Equal(new[] { "103" }, claim.Claimed);
        using var json = JsonDocument.Parse(File.ReadAllText(LedgerFile));
        var items = json.RootElement.GetProperty("Items"); // still the bare legacy shape: an older build reads it
        Assert.Equal(3, items.EnumerateObject().Count());
        Assert.Equal(at, items.GetProperty("101").GetDateTimeOffset());
        Assert.False(json.RootElement.TryGetProperty(JsonDocumentFile<object>.EnvelopeVersionProperty, out _));
    }

    [Fact]
    public void Legacy_seen_lists_and_resolution_evidence_load_unchanged()
    {
        File.WriteAllText(Path.Combine(_folder, "capture-seen.json"), JsonSerializer.Serialize(new HashSet<string> { "teams:1", "mail:2" }));
        var seen = Seen().Load();
        Assert.Equal(LedgerAvailability.Ready, seen.Availability);
        Assert.Equal(new[] { "teams:1", "mail:2" }, seen.Keys);

        var recent = DateTimeOffset.Now.AddDays(-2);
        File.WriteAllText(Path.Combine(_folder, "resolved-attention-keys.json"),
            JsonSerializer.Serialize(new Dictionary<string, DateTimeOffset> { ["Email:1"] = recent, ["old"] = DateTimeOffset.Now.AddDays(-40) }));
        var resolved = new ResolvedAttentionStore(StateRegistrations.ResolvedAttentionKeys, _folder, new StateEstablishment(_folder)).Load();
        Assert.Equal(LedgerAvailability.Ready, resolved.Availability);
        Assert.True(resolved.Keys.ContainsKey("email:1")); // case-insensitive, as before
        Assert.False(resolved.Keys.ContainsKey("old"));   // the existing 30-day window
    }

    [Fact]
    public void Seen_list_trimming_and_bytes_match_the_legacy_writer()
    {
        var list = Seen(capacity: 3);
        list.Add(["a", "b", "c"]);
        var update = list.Add(["b", "d"]);
        Assert.Equal(new[] { "d" }, update.Added);
        // Legacy: set (insertion order) TakeLast(3) serialised as an array.
        var legacy = new HashSet<string> { "a", "b", "c", "d" }.TakeLast(3).ToHashSet();
        Assert.Equal(JsonSerializer.Serialize(legacy), File.ReadAllText(Path.Combine(_folder, "capture-seen.json")));
    }

    [Fact]
    public void Resolution_evidence_merges_case_variants_instead_of_failing_to_load()
    {
        var file = Path.Combine(_folder, "resolved-attention-keys.json");
        var now = DateTimeOffset.Now;
        File.WriteAllText(file, $"{{\"Key\":\"{now.AddDays(-3):O}\",\"key\":\"{now.AddDays(-1):O}\"}}");
        var store = new ResolvedAttentionStore(StateRegistrations.ResolvedAttentionKeys, _folder, new StateEstablishment(_folder));
        var loaded = store.Load();
        Assert.Single(loaded.Keys);
        Assert.Equal(now.AddDays(-1), loaded.Keys["KEY"], TimeSpan.FromSeconds(1));
        Assert.Equal(LedgerAvailability.Ready, store.Record("other", now));
        Assert.Equal(2, store.Load().Keys.Count);
    }

    // ---- duplicates, atomic additions, concurrency, multiple instances ----

    [Fact]
    public void Duplicate_identifiers_are_claimed_once()
    {
        var ledger = Ledger();
        Assert.Equal(new[] { "1", "2" }, ledger.Claim(["1", "1", "2", ""]).Claimed);
        Assert.Empty(ledger.Claim(["1", "2"]).Claimed);
        Assert.Equal(new[] { "3" }, ledger.Claim(["2", "3"]).Claimed);
    }

    [Fact]
    public async Task Concurrent_claims_from_several_instances_lose_no_updates()
    {
        var instances = Enumerable.Range(0, 4).Select(_ => Ledger()).ToList();
        var ids = Enumerable.Range(0, 200).Select(i => $"t{i}").ToList();
        await Task.WhenAll(ids.Select((id, i) => Task.Run(() => instances[i % 4].Claim([id]), TestContext.Current.CancellationToken)));
        var snapshot = Ledger().Load();
        Assert.All(ids, id => Assert.True(snapshot.Contains(id), id));
    }

    [Fact]
    public async Task A_contended_id_is_claimed_by_exactly_one_caller()
    {
        var instances = Enumerable.Range(0, 5).Select(_ => Ledger()).ToList();
        var winners = new ConcurrentBag<int>();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() =>
        {
            if (instances[i % 5].Claim(["same-ticket"]).IsClaimed("same-ticket")) winners.Add(i);
        }, TestContext.Current.CancellationToken)));
        Assert.Single(winners);
    }

    [Fact]
    public async Task Concurrent_seen_list_additions_are_merged_not_overwritten()
    {
        var a = Seen();
        var b = Seen();
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => (i % 2 == 0 ? a : b).Add([$"k{i}"]), TestContext.Current.CancellationToken)));
        var keys = Seen().Load().Keys;
        Assert.Equal(100, keys.Count);
    }

    [Fact]
    public void The_cross_process_lock_name_is_stable_and_case_insensitive()
    {
        var name = StateProcessLock.NameFor(@"C:\Users\x\AppData\Local\Nekomata\halo-triage.json");
        Assert.Equal(name, StateProcessLock.NameFor(@"c:\users\X\appdata\local\nekomata\HALO-TRIAGE.json"));
        Assert.StartsWith("Local\\Nekomata.State.", name, StringComparison.Ordinal);
        using var held = StateProcessLock.Acquire(Path.Combine(_folder, "held.json"), TimeSpan.FromSeconds(1));
        Assert.True(held.Acquired);
    }

    [Fact]
    public async Task An_update_waits_for_a_holder_in_another_thread_and_reports_busy_on_timeout()
    {
        var file = Path.Combine(_folder, "busy.json");
        var doc = new JsonDocumentFile<List<string>>("test.busy", file, new JsonStateOptions<List<string>>());
        using var gate = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // Another "process": a different thread holding the named mutex (the per-process lock isn't involved).
        var holder = Task.Factory.StartNew(() =>
        {
            using var held = StateProcessLock.Acquire(Path.GetFullPath(file), TimeSpan.FromSeconds(5));
            gate.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        gate.Wait(TestContext.Current.CancellationToken);
        var busy = doc.Update(_ => ["x"], TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(200));
        Assert.Equal(StateUpdateStatus.Busy, busy.Status);
        Assert.False(File.Exists(file));
        release.Set();
        await holder;
        Assert.Equal(StateUpdateStatus.Written, doc.Update(_ => ["x"], TestContext.Current.CancellationToken).Status);
    }

    // ---- missing, corrupt, lost ----

    [Fact]
    public void Missing_is_first_use_but_corrupt_is_unavailable_and_never_empty()
    {
        Assert.Equal(LedgerAvailability.FirstUse, Ledger().Load().Availability);
        File.WriteAllText(LedgerFile, "{\"Items\":{\"1\":");
        var before = File.ReadAllBytes(LedgerFile);
        var ledger = Ledger();
        var snapshot = ledger.Load();
        Assert.Equal(LedgerAvailability.Unavailable, snapshot.Availability);
        Assert.Equal(StateFailureKind.Corrupt, snapshot.Failure!.Kind);

        var claim = ledger.Claim(["2"]);
        Assert.Equal(LedgerAvailability.Unavailable, claim.Availability);
        Assert.Empty(claim.Claimed);
        Assert.Equal(LedgerAvailability.Unavailable, ledger.Baseline(["3"]).Availability);
        Assert.Equal(before, File.ReadAllBytes(LedgerFile));
        Assert.Single(Directory.GetFiles(Path.Combine(_folder, JsonDocumentFile<object>.QuarantineFolderName)));
    }

    [Fact]
    public void Established_state_that_disappears_is_lost_not_a_first_run()
    {
        var ledger = Ledger();
        Assert.Equal(new[] { "1" }, ledger.Claim(["1"]).Claimed);
        File.Delete(LedgerFile);

        var restarted = Ledger();
        var snapshot = restarted.Load();
        Assert.Equal(LedgerAvailability.Lost, snapshot.Availability);
        Assert.Contains(_sink.Reports, f => f.Kind == StateFailureKind.Lost && f.StateId == StateRegistrations.LedgerPreparedReplies);
        var refused = restarted.Claim(["1"]);
        Assert.Equal(LedgerAvailability.Lost, refused.Availability);
        Assert.Empty(refused.Claimed);
        Assert.False(File.Exists(LedgerFile));

        // Re-established from what is visible now; then normal claiming resumes.
        Assert.True(restarted.Baseline(["1", "2"]).Committed);
        Assert.Empty(restarted.Claim(["1", "2"]).Claimed);
        Assert.Equal(new[] { "3" }, restarted.Claim(["3"]).Claimed);
    }

    [Fact]
    public void An_unreadable_establishment_record_treats_a_missing_ledger_as_lost()
    {
        var establishment = new StateEstablishment(_folder);
        Directory.CreateDirectory(Path.GetDirectoryName(establishment.FilePath)!);
        File.WriteAllText(establishment.FilePath, "not json");
        Assert.Equal(EstablishmentStatus.Unknown, establishment.StatusOf(StateRegistrations.LedgerPreparedReplies));
        Assert.Equal(LedgerAvailability.Lost, Ledger().Load().Availability);
    }

    [Fact]
    public void Seen_lists_distinguish_first_use_lost_and_unavailable()
    {
        var list = Seen();
        Assert.Equal(LedgerAvailability.FirstUse, list.Load().Availability);
        Assert.True(list.Add(["a"]).Committed);
        File.Delete(list.FilePath);
        Assert.Equal(LedgerAvailability.Lost, Seen().Load().Availability);
        File.WriteAllText(list.FilePath, "[\"a\",");
        Assert.Equal(LedgerAvailability.Unavailable, Seen().Load().Availability);
        Assert.Equal(LedgerAvailability.Unavailable, Seen().Add(["b"]).Availability);
        Assert.Equal("[\"a\",", File.ReadAllText(list.FilePath));
    }

    // ---- failed writes and duplicate prevention ----

    [Fact]
    public void A_failed_write_keeps_the_valid_history_and_claims_nothing()
    {
        Ledger().Claim(["1"]);
        var before = File.ReadAllBytes(LedgerFile);
        var faulty = new FaultyFileSystem { FailReplace = true };
        var claim = Ledger(faulty).Claim(["2"]);
        Assert.Equal(LedgerAvailability.Unavailable, claim.Availability);
        Assert.Empty(claim.Claimed);
        Assert.Equal(before, File.ReadAllBytes(LedgerFile));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        Assert.Contains(_sink.Reports, f => f.Kind == StateFailureKind.WriteFailed);
    }

    [Fact]
    public void No_external_action_runs_when_its_claim_cannot_be_persisted()
    {
        var actions = new SimulatedActions();
        Ledger().Baseline([]); // established, empty
        actions.RunOnce(Ledger(new FaultyFileSystem { FailReplace = true }), ["ticket-7"]);
        Assert.Equal(0, actions.Count("ticket-7"));
        actions.RunOnce(Ledger(), ["ticket-7"]); // storage healthy again: done once
        actions.RunOnce(Ledger(), ["ticket-7"]); // and never again
        Assert.Equal(1, actions.Count("ticket-7"));
    }

    [Fact]
    public void A_corrupt_ledger_fails_closed_and_repeats_nothing()
    {
        var actions = new SimulatedActions();
        actions.RunOnce(Ledger(), ["a"]);
        File.WriteAllText(LedgerFile, "{");
        for (var run = 0; run < 5; run++) actions.RunOnce(Ledger(), ["a", "b"]);
        Assert.Equal(1, actions.Count("a"));
        Assert.Equal(0, actions.Count("b"));
    }

    [Fact]
    public void After_a_restart_handled_items_are_not_repeated()
    {
        var actions = new SimulatedActions();
        actions.RunOnce(Ledger(), ["m1", "m2"]);
        actions.RunOnce(Ledger(), ["m1", "m2", "m3"]); // new instance = restart
        Assert.Equal(new[] { 1, 1, 1 }, new[] { "m1", "m2", "m3" }.Select(actions.Count));
    }

    [Fact]
    public void Replaying_an_already_processed_day_gives_identical_handled_decisions_and_no_actions()
    {
        var day = Enumerable.Range(1, 30).Select(i => $"mail:{i}").ToList();
        var first = new SimulatedActions();
        var decisions1 = first.RunOnce(Ledger(), day);
        var replay = new SimulatedActions();
        var decisions2 = replay.RunOnce(Ledger(), day);
        Assert.Equal(day, decisions1);           // day 1: all handled now
        Assert.Empty(decisions2);                // replay: nothing new
        Assert.Equal(0, replay.Total);
        Assert.All(day, id => Assert.True(Ledger().Load().Contains(id)));
    }

    [Fact]
    public void An_uncertain_outcome_is_not_retried_automatically()
    {
        var actions = new SimulatedActions { FailOn = "x" }; // the call times out: did the service apply it? unknown
        Assert.Throws<TimeoutException>(() => actions.RunOnce(Ledger(), ["x"]));
        actions.FailOn = null;
        actions.RunOnce(Ledger(), ["x"]); // after a restart
        Assert.Equal(1, actions.Attempts("x"));
        Assert.True(Ledger().Load().Contains("x")); // recorded: left for reconciliation or review, never replayed
    }

    [Fact]
    public void A_lost_seen_list_is_re_established_without_a_notification_storm()
    {
        var notifications = 0;
        void Scan(SeenKeyList list, IEnumerable<string> visible)
        {
            var seen = list.Load();
            if (seen.Availability is LedgerAvailability.Unavailable or LedgerAvailability.Busy) return;
            if (seen.Availability == LedgerAvailability.Lost) { list.Add(visible); return; } // the consumers' policy
            notifications += list.Add(visible.Where(k => !seen.Contains(k))).Added.Count;
        }
        var inbox = Enumerable.Range(0, 50).Select(i => $"mail:{i}").ToList();
        Scan(Seen(), inbox);
        Assert.Equal(50, notifications);
        File.Delete(Path.Combine(_folder, "capture-seen.json"));
        Scan(Seen(), inbox);
        Scan(Seen(), inbox.Append("mail:new"));
        Assert.Equal(51, notifications);
    }

    [Fact]
    public void A_corrupt_list_raises_one_notification_however_often_it_is_read()
    {
        File.WriteAllText(Path.Combine(_folder, "capture-seen.json"), "[");
        var notified = new List<StateFailure>();
        var monitor = new StateHealthMonitor(notified.Add);
        var list = new SeenKeyList(StateRegistrations.SeenCapture, _folder, "capture-seen.json", 10, new StateEstablishment(_folder), monitor);
        for (var i = 0; i < 10; i++) { list.Load(); list.Add(["k"]); }
        Assert.Single(notified.Select(f => f.ContentHash).Distinct());
        Assert.Equal(2, notified.Count); // Corrupt + WriteBlocked for the same bytes: one Needs-you item (same key)
    }

    // ---- retention (existing behaviour, unchanged) ----

    [Fact]
    public void Entries_outside_the_existing_window_drop_out_on_save_as_before()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-01T09:00:00Z"));
        var ledger = Ledger(clock: clock, days: 7);
        ledger.Claim(["old"]);
        clock.Now = clock.Now.AddDays(8);
        ledger.Claim(["new"]);
        var snapshot = ledger.Load();
        Assert.False(snapshot.Contains("old"));
        Assert.True(snapshot.Contains("new"));
    }

    // ---- markers ----

    [Fact]
    public async Task Markers_are_created_once_even_when_raced()
    {
        var marker = Path.Combine(_folder, "team-digest-2026-11-30.done");
        var results = new ConcurrentBag<MarkerResult>();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => results.Add(MarkerFiles.TryCreate(marker, "x")), TestContext.Current.CancellationToken)));
        Assert.Single(results, r => r == MarkerResult.Created);
        Assert.Equal(19, results.Count(r => r == MarkerResult.AlreadyExists));
        Assert.Equal("x", File.ReadAllText(marker));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void An_interrupted_marker_write_leaves_no_marker_and_no_temporary_file()
    {
        var marker = Path.Combine(_folder, "handoff-2026-12-01.done");
        Assert.Equal(MarkerResult.Failed, MarkerFiles.TryCreate(marker, "x", new FaultyFileSystem { FailWrite = true }));
        Assert.False(File.Exists(marker));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(MarkerResult.Created, MarkerFiles.TryCreate(marker, "x"));
    }

    // ---- backup compatibility (A1.2 changes no backup behaviour) ----

    [Fact]
    public void Backup_eligibility_is_unchanged_and_the_establishment_record_is_not_backed_up()
    {
        foreach (var name in new[] { "prepared-replies.json", "meeting-follow-through.json", "report-intake.json", "prepared-replies.json" })
            Assert.True(StateFilePolicy.MayBackUp(name, LegacyLedger(("1", DateTimeOffset.Now))), name);
        foreach (var name in new[] { "capture-seen.json", "approvals-seen.json", "invites-seen.json", "renewals-seen.json", "teams-seen.json", "resolved-attention-keys.json" })
            Assert.False(StateFilePolicy.MayBackUp(name, "[]"), name);

        Ledger().Claim(["1"]);
        Assert.True(File.Exists(new StateEstablishment(_folder).FilePath));
        var candidates = StateFilePolicy.BackupCandidates(_folder).Select(f => f.Name).ToList();
        Assert.Contains("prepared-replies.json", candidates);
        Assert.DoesNotContain("established.json", candidates);

        var registry = StateRegistrations.CreateDefault();
        foreach (var d in StateRegistrations.HandledState().Where(d => d.Location.EndsWith(".json") && !d.Location.Contains('\\')))
            Assert.Equal(StateFilePolicy.MayBackUp(d.Location, "[]"), d.Backup == StateBackupEligibility.Eligible);
        Assert.Empty(registry.Validate());
    }

    // ---- helpers ----

    /// <summary>A simulated feature: claims first, then acts only on what it claimed (the A1.2 consumer pattern).</summary>
    private sealed class SimulatedActions
    {
        private readonly Dictionary<string, int> _done = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
        public string? FailOn { get; set; }
        public int Total => _done.Values.Sum();
        public int Count(string id) => _done.GetValueOrDefault(id);
        public int Attempts(string id) => _attempts.GetValueOrDefault(id);

        public List<string> RunOnce(HandledActionLedger ledger, IEnumerable<string> visible)
        {
            var snapshot = ledger.Load();
            if (snapshot.Availability is LedgerAvailability.Unavailable or LedgerAvailability.Busy) return [];
            if (snapshot.Availability == LedgerAvailability.Lost) { ledger.Baseline(visible); return []; }
            var claim = ledger.Claim(visible.Where(id => !snapshot.Contains(id)));
            foreach (var id in claim.Claimed)
            {
                _attempts[id] = Attempts(id) + 1;
                if (id == FailOn) throw new TimeoutException("simulated: outcome unknown");
                _done[id] = Count(id) + 1;
            }
            return claim.Claimed.ToList();
        }
    }

    private sealed class RecordingSink : IStateFailureSink
    {
        public List<StateFailure> Reports { get; } = [];
        public void Report(StateFailure failure) { lock (Reports) Reports.Add(failure); }
        public void MarkHealthy(string stateId) { }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FaultyFileSystem : IStateFileSystem
    {
        private readonly PhysicalStateFileSystem _real = PhysicalStateFileSystem.Instance;
        public bool FailReplace { get; init; }
        public bool FailWrite { get; init; }
        public bool FileExists(string path) => _real.FileExists(path);
        public byte[] ReadAllBytes(string path) => _real.ReadAllBytes(path);
        public void WriteNewFileDurably(string path, byte[] bytes)
        {
            if (FailWrite)
            {
                File.WriteAllBytes(path, bytes.Take(1).ToArray()); // a partial temporary file, then the failure
                throw new IOException("injected: disk full");
            }
            _real.WriteNewFileDurably(path, bytes);
        }
        public void Replace(string source, string destination) { if (FailReplace) throw new IOException("injected"); _real.Replace(source, destination); }
        public void MoveNew(string source, string destination) { if (FailReplace) throw new IOException("injected"); _real.MoveNew(source, destination); }
        public void Copy(string source, string destination) => _real.Copy(source, destination);
        public void Delete(string path) => _real.Delete(path);
        public void CreateDirectory(string path) => _real.CreateDirectory(path);
        public IEnumerable<string> EnumerateFiles(string directory, string pattern) => _real.EnumerateFiles(directory, pattern);
    }
}
