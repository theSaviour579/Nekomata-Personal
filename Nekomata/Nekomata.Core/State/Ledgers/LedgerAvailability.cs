namespace Nekomata.Core.State.Ledgers;

/// <summary>
/// How far a "handled" record can be trusted right now (A1.2). Consumers decide what each means for their own domain;
/// the stores only report it. An unreadable record is never presented as an empty history.
/// </summary>
public enum LedgerAvailability
{
    /// <summary>Read successfully: its contents are the full history.</summary>
    Ready,
    /// <summary>No file and never established before: a genuine first use.</summary>
    FirstUse,
    /// <summary>No file, but it had been established before (or that can't be confirmed): the history was lost.</summary>
    Lost,
    /// <summary>The file exists but can't be read safely (corrupt, invalid, newer format, locked). It is kept, quarantined and reported.</summary>
    Unavailable,
    /// <summary>Another process held the file past the timeout; nothing was read or written. Try again next run.</summary>
    Busy
}

internal static class LedgerOutcome
{
    public static LedgerAvailability From(StateReadStatus status) => status switch
    {
        StateReadStatus.Loaded => LedgerAvailability.Ready,
        StateReadStatus.Cancelled => LedgerAvailability.Busy,
        _ => LedgerAvailability.Unavailable
    };

    /// <summary>A missing file: first use unless it had been established (or the record of that is unreadable).</summary>
    public static LedgerAvailability ForMissing(EstablishmentStatus establishment) =>
        establishment == EstablishmentStatus.NotEstablished ? LedgerAvailability.FirstUse : LedgerAvailability.Lost;

    public static StateFailure LostFailure(string stateId, string fileName, TimeProvider clock, EstablishmentStatus establishment) => new(
        stateId, fileName, StateFailureKind.Lost,
        establishment == EstablishmentStatus.Established
            ? "The file Guardian kept here has disappeared since it was last used."
            : "The file is missing and Guardian can't confirm this is a first run.",
        "", "", clock.GetUtcNow());
}
