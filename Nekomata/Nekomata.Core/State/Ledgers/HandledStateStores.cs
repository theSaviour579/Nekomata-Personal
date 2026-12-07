namespace Nekomata.Core.State.Ledgers;

/// <summary>
/// The desktop's handled-action ledgers, seen-lists and resolution evidence (A1.2), each a typed store with its own
/// file, window and capacity exactly as before. One instance per state folder; every store shares the failure sink and
/// the establishment record. No business rules here: each feature decides what to do when its record is unavailable
/// or lost (see docs/architecture/a1-2).
/// </summary>
public sealed class HandledStateStores
{
    public HandledStateStores(string stateFolder, IStateFailureSink? sink = null, IStateFileSystem? fileSystem = null, TimeProvider? clock = null)
    {
        StateFolder = stateFolder;
        Establishment = new StateEstablishment(stateFolder, sink, fileSystem, clock);
        HandledActionLedger Ledger(string id, string file, int days) => new(id, stateFolder, file, TimeSpan.FromDays(days), Establishment, sink, fileSystem, clock);
        SeenKeyList Seen(string id, string file, int capacity) => new(id, stateFolder, file, capacity, Establishment, sink, fileSystem, clock);

        PreparedReplies = Ledger(StateRegistrations.LedgerPreparedReplies, "prepared-replies.json", 7);
        MeetingFollowThrough = Ledger(StateRegistrations.LedgerMeetingFollowThrough, "meeting-follow-through.json", 30);

        CaptureSeen = Seen(StateRegistrations.SeenCapture, "capture-seen.json", 2000);
        ApprovalsSeen = Seen(StateRegistrations.SeenApprovals, "approvals-seen.json", 4000);
        InvitesSeen = Seen(StateRegistrations.SeenInvites, "invites-seen.json", 2000);
        TeamsSeen = Seen(StateRegistrations.SeenTeams, "teams-seen.json", 5000);

        ResolvedAttention = new ResolvedAttentionStore(StateRegistrations.ResolvedAttentionKeys, stateFolder, Establishment, sink, fileSystem, clock);
    }

    public string StateFolder { get; }
    public StateEstablishment Establishment { get; }

    /// <summary>Emails a reply was considered or drafted for (7 days). Outlook drafts only; nothing is sent.</summary>
    public HandledActionLedger PreparedReplies { get; }
    /// <summary>Teams meetings followed through (30 days): tasks created from the transcript, a follow-up drafted.</summary>
    public HandledActionLedger MeetingFollowThrough { get; }

    /// <summary>Quick-capture notes already turned into tasks (Teams, To Do, self-sent email). External-action dedupe.</summary>
    public SeenKeyList CaptureSeen { get; }
    public SeenKeyList ApprovalsSeen { get; }
    public SeenKeyList InvitesSeen { get; }
    public SeenKeyList TeamsSeen { get; }

    public ResolvedAttentionStore ResolvedAttention { get; }

    public IEnumerable<HandledActionLedger> Ledgers => [PreparedReplies, MeetingFollowThrough];
    public IEnumerable<SeenKeyList> SeenLists => [CaptureSeen, ApprovalsSeen, InvitesSeen, TeamsSeen];
}
