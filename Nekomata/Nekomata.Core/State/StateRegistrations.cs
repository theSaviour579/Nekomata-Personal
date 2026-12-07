namespace Nekomata.Core.State;

/// <summary>
/// The state registered so far. Only migrated state is registered; everything else is still described by the A1.0
/// register (docs/architecture/a1-0/state-register.json) until its own migration stage. Descriptors record today's
/// backup and sync behaviour: A1.1 changes neither.
/// </summary>
public static class StateRegistrations
{
    public const string NeedsYouKeepLoud = "needs-you.keep-loud";
    public const string NeedsYouQuietenedAnnounced = "needs-you.quietened-announced";
    public const string DecisionCardsNeverSuggest = "decision-cards.never-suggest";

    // A1.2: handled ledgers, seen-lists, resolution evidence, the establishment record and once-per-period markers.
    public const string LedgerPreparedReplies = "ledger.prepared-replies";
    public const string LedgerMeetingFollowThrough = "ledger.meeting-follow-through";
    public const string SeenCapture = "seen.capture";
    public const string SeenApprovals = "seen.approvals";
    public const string SeenInvites = "seen.invites";
    public const string SeenTeams = "seen.teams";
    public const string ResolvedAttentionKeys = "needs-you.resolved-keys";
    public const string MarkerMorningBriefing = "marker.morning-briefing";
    public const string MarkerDayReview = "marker.day-review";
    public const string MarkerHandoff = "marker.handoff";
    public const string MarkerProjectUpdate = "marker.project-update";

    /// <summary>Needs-you suppression preferences: the A1.1 pilot.</summary>
    public static IEnumerable<StateDescriptor> NeedsYouPreferences()
    {
        yield return Preference(NeedsYouKeepLoud, "NeedsYou", "needs-you-keep.json");
        yield return Preference(NeedsYouQuietenedAnnounced, "NeedsYou", "needs-you-quietened.json");
        yield return Preference(DecisionCardsNeverSuggest, "DecisionCards", "never-suggest.json");
    }

    /// <summary>
    /// A1.2: handled-action ledgers, seen-lists, Needs-you resolution evidence and the establishment record. Each is
    /// classified individually; backup eligibility records today's behaviour and is NOT changed in A1.2 (decision D7:
    /// the proposals are in docs/architecture/a1-2, for A1.4).
    /// </summary>
    public static IEnumerable<StateDescriptor> HandledState()
    {
        // The four ledgers: top-level *.json, so today's nightly backup copies them (they are deduplication evidence).
        yield return Ledger(LedgerPreparedReplies, "PreparedReplies", "prepared-replies.json");
        yield return Ledger(LedgerMeetingFollowThrough, "MeetingFollowThrough", "meeting-follow-through.json");
        // Seen-lists and resolution evidence: excluded from backup today by StateFilePolicy.Rebuildable (unchanged).
        yield return Excluded(SeenCapture, "Capture", "capture-seen.json");
        yield return Excluded(SeenApprovals, "Approvals", "approvals-seen.json");
        yield return Excluded(SeenInvites, "CalendarDefence", "invites-seen.json");
        yield return Excluded(SeenTeams, "TeamsWatch", "teams-seen.json");
        yield return Excluded(ResolvedAttentionKeys, "NeedsYou", "resolved-attention-keys.json");
        // In a subfolder, so the top-level-only backup and web sync don't see it.
        yield return Excluded(StateEstablishment.StateId, "StateInfrastructure", StateEstablishment.RelativePath) with
        {
            RegisterEntry = StateDescriptor.IntroducedAfterA10
        };
    }

    /// <summary>
    /// Suppliers the user added to the IT expenditure by account code (introduced after A1.0). A preference like the
    /// Needs-you ones: top-level *.json, so the nightly state backup copies it; not web-synced.
    /// </summary>
    /// <summary>A1.2: once-per-period marker families (existence is the state; never backed up: not *.json).</summary>
    public static IEnumerable<StateDescriptor> MarkerFamilies()
    {
        yield return Marker(MarkerMorningBriefing, "MorningBrief", "morning-briefing-*.done");
        yield return Marker(MarkerDayReview, "DayReview", "day-review-*.done");
        yield return Marker(MarkerHandoff, "Handoff", "handoff-*.done");
        yield return Marker(MarkerProjectUpdate, "ProjectAutopilot", "project-update-*.done");
    }

    public static StateRegistry CreateDefault()
    {
        var registry = new StateRegistry();
        foreach (var d in NeedsYouPreferences().Concat(HandledState()).Concat(MarkerFamilies())) registry.Register(d);
        return registry;
    }

    private static StateDescriptor Ledger(string id, string domain, string file) => new(
        id, domain, StateStorage.LocalJsonFile, file, SchemaVersion: 1,
        StateCategory.TransientExecution, StateSensitivity.Internal, StateOwnership.Work,
        StateBackupEligibility.Eligible, StateSyncEligibility.None,
        StateRecoverability.FromBackup, StateCorruptionPolicy.QuarantineAndBlock, RegisterEntry: "{name}.json");

    private static StateDescriptor Excluded(string id, string domain, string file) => new(
        id, domain, StateStorage.LocalJsonFile, file, SchemaVersion: 1,
        StateCategory.TransientExecution, StateSensitivity.Internal, StateOwnership.Work,
        StateBackupEligibility.Excluded, StateSyncEligibility.None,
        StateRecoverability.Rebuildable, StateCorruptionPolicy.QuarantineAndBlock);

    private static StateDescriptor Marker(string id, string domain, string pattern) => new(
        id, domain, StateStorage.LocalMarkerFiles, pattern, SchemaVersion: 1,
        StateCategory.TransientExecution, StateSensitivity.Internal, StateOwnership.Work,
        StateBackupEligibility.Excluded, StateSyncEligibility.None,
        StateRecoverability.Rebuildable, StateCorruptionPolicy.ExistenceOnly);

    private static StateDescriptor Preference(string id, string domain, string file) => new(
        id, domain, StateStorage.LocalJsonFile, file, SchemaVersion: 1,
        StateCategory.UserPreferences, StateSensitivity.Internal, StateOwnership.Work,
        // Unchanged from before A1.1: top-level *.json files are copied by the nightly state backup; not web-synced.
        StateBackupEligibility.Eligible, StateSyncEligibility.None,
        StateRecoverability.FromBackup, StateCorruptionPolicy.QuarantineAndBlock);
}
