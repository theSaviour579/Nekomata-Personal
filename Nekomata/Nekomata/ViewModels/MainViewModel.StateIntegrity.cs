using System.IO;
using System.Windows;
using Nekomata.Core.Guardian.Preferences;
using Nekomata.Core.State;

namespace Nekomata.UI.ViewModels;

// State integrity (A1.1). State moved onto the shared infrastructure (Nekomata.Core.State) reports a file it can't use
// here, once per distinct problem: a Needs-you item saying what happened and how to recover, and a job-health record.
// The report is posted to the dispatcher, so it never runs inside the failing store's own call and never touches that
// store. Pilot: the Needs-you suppression preferences (needs-you-keep, needs-you-quietened, never-suggest).
public partial class MainViewModel
{
    private static string StateRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nekomata Personal");
    private StateHealthMonitor? _stateHealth;
    private NeedsYouPreferencesStore? _needsYouPreferences;
    private StateRegistry? _stateRegistry;

    private StateHealthMonitor StateHealth => _stateHealth ??= new StateHealthMonitor(OnStateFailure, OnStateRecovered);
    private NeedsYouPreferencesStore NeedsYouPreferences => _needsYouPreferences ??= new NeedsYouPreferencesStore(StateRoot, StateHealth);
    private StateRegistry StateRegistry => _stateRegistry ??= StateRegistrations.CreateDefault();

    private void OnStateFailure(StateFailure failure)
    {
        void Raise()
        {
            try
            {
                Beat("state-integrity", false, $"{failure.FileName}: {failure.Kind}");
                if (failure.Kind == StateFailureKind.Lost)
                {
                    // Not cleared by recovery: re-establishing a lost record is immediate, but the user should still see it happened.
                    RaiseAttention($"state-lost:{failure.StateId}:{failure.DetectedAt.LocalDateTime:yyyyMMdd}", "Guardian", "Warning",
                        $"Guardian's record {failure.FileName} went missing", StateLostDetail(failure), "none");
                    return;
                }
                // One item per file and content: a later "not saved" for the same bad file updates it instead of adding one.
                RaiseAttention($"state-failure:{failure.StateId}:{(failure.ContentHash.Length > 0 ? failure.ContentHash : "io")}", "Guardian", "Warning",
                    $"Guardian couldn't use {failure.FileName}", StateFailureDetail(failure), "none");
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"State failure report skipped ({ex.GetType().Name})."); }
        }
        if (Application.Current?.Dispatcher is { } dispatcher) dispatcher.BeginInvoke(Raise);
        else Raise();
    }

    /// <summary>What stands down while a record is unusable (A1.2 ledgers and seen-lists); empty for preferences.</summary>
    private static string StateConsequence(string stateId) => stateId switch
    {
        StateRegistrations.LedgerPreparedReplies => "Reply drafting is paused so no email gets a second draft.",
        StateRegistrations.LedgerMeetingFollowThrough => "Meeting follow-through is paused so no meeting's tasks are created twice.",
        StateRegistrations.SeenCapture => "Quick capture is paused so no note becomes a task twice.",
        StateRegistrations.SeenApprovals => "Approval spotting is paused so you don't get repeat approval items.",
        StateRegistrations.SeenInvites => "Invite checks are paused so you don't get repeat invite items.",
        StateRegistrations.SeenTeams => "Teams message summaries are paused so you don't get repeat alerts.",
        StateRegistrations.ResolvedAttentionKeys => "Items you resolve are remembered only until Nekomata restarts, so some may come back after a restart.",
        _ => ""
    };

    private static string StateLostDetail(StateFailure f)
    {
        var what = StateConsequence(f.StateId).Length > 0 && f.StateId != StateRegistrations.ResolvedAttentionKeys
            ? " Guardian has started a new record from what it can see now, counting all of it as already handled, so nothing is done twice. Anything that arrived while the record was missing may have been skipped: check it if it matters."
            : " Guardian carries on with an empty record; some items you'd already dealt with may come back once.";
        return $"{f.Reason}{what} If the file was moved deliberately, nothing else is needed. It belongs in %LOCALAPPDATA%\\Nekomata.";
    }

    private void OnStateRecovered(string stateId)
    {
        void Clear()
        {
            try { ResolveAttentionByPrefix($"state-failure:{stateId}:"); Beat("state-integrity", true); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"State recovery report skipped ({ex.GetType().Name})."); }
        }
        if (Application.Current?.Dispatcher is { } dispatcher) dispatcher.BeginInvoke(Clear);
        else Clear();
    }

    private static string StateFailureDetail(StateFailure f)
    {
        var copy = f.QuarantineCopy.Length > 0 ? $" A copy is saved as {JsonDocumentFile<object>.QuarantineFolderName}\\{f.QuarantineCopy}." : "";
        return f.Kind is StateFailureKind.WriteFailed
            ? $"A change couldn't be saved ({f.Reason}) The previous file is unchanged; the change lasts until Nekomata restarts."
            : StateConsequence(f.StateId) is { Length: > 0 } paused && f.StateId != StateRegistrations.ResolvedAttentionKeys
                ? $"{f.Reason}{copy} Guardian has left the file as it is and won't save over it. {paused} To recover: repair the file, or " +
                  "close Nekomata, rename the file and start Nekomata again: Guardian then starts a new record from what it can see, " +
                  "counting all of it as already handled, so nothing is repeated. Both are in %LOCALAPPDATA%\\Nekomata."
                : $"{f.Reason}{copy} Guardian has left the file as it is and won't save over it, and meanwhile behaves as if the list " +
                  "were empty. " + StateConsequence(f.StateId) + " To recover: repair the file, or close Nekomata, rename the file and start Nekomata again (it starts " +
                  $"a new, empty list). Both are in %LOCALAPPDATA%\\Nekomata.";
    }

    /// <summary>Warning mode: reports registry problems and how much local state isn't registered yet. Never blocks start-up.</summary>
    private void CheckStateRegistry()
    {
        try
        {
            foreach (var warning in StateRegistry.Validate())
                System.Diagnostics.Debug.WriteLine($"State registry warning ({warning.Kind}) {warning.Subject}: {warning.Message}");
            var observed = Directory.Exists(StateRoot)
                ? Directory.EnumerateFiles(StateRoot, "*.json").Select(p => Path.GetFileName(p)!).ToList()
                : new List<string>();
            var unregistered = StateCoverage.UnregisteredLocalFiles(StateRegistry, observed, []).Count;
            System.Diagnostics.Debug.WriteLine($"State registry (warning mode): {StateRegistry.All.Count} registered, {unregistered} of {observed.Count} state files not yet registered.");
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"State registry check skipped ({ex.GetType().Name})."); }
    }
}
