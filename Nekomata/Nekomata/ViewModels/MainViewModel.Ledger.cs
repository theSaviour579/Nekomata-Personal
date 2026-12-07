using Nekomata.Core.State.Ledgers;

namespace Nekomata.UI.ViewModels;

// Handled ledgers, seen-lists and Needs-you resolution evidence (A1.2). Background features act on each email, ticket,
// meeting or note once, across restarts and across desktop processes:
//   * ids are claimed on disk (an atomic read-modify-write of the latest file) BEFORE the feature acts, and a feature acts
//     only on what it claimed. A crash after claiming skips the action; it is never repeated. No exactly-once is claimed.
//   * an unreadable record is never treated as empty: it is kept, quarantined and reported once (Needs you, Job health),
//     and the feature that depends on it stands down - no automatic action, no notifications - until it is recovered.
//   * a record that existed before and has disappeared is "lost": reported, then re-established from what is visible now
//     (everything visible counts as handled), so nothing visible now is repeated; items that arrived meanwhile may be skipped.
// The files, formats, windows and capacities are those used before A1.2 (docs/architecture/a1-2).
public partial class MainViewModel
{
    private HandledStateStores? _handledState;
    private HandledStateStores HandledState => _handledState ??= new HandledStateStores(StateRoot, StateHealth);

    /// <summary>True when a feature must stand down this run because its record can't be trusted (reported already).</summary>
    private static bool StandDown(LedgerAvailability availability) =>
        availability is LedgerAvailability.Unavailable or LedgerAvailability.Busy;
}
