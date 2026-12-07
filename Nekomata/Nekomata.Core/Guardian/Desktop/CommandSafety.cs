namespace Nekomata.Core.Guardian.Desktop;

/// <summary>
/// Two safety rules for confirmations and remote commands. A command sent from the web while the PC was off or asleep
/// is not run when it wakes up hours later; and "do it" only ever approves the proposal the user could actually have seen
/// when he said it - never one that replaced it a moment before. Pure, so it's tested.
/// </summary>
public static class CommandSafety
{
    public static readonly TimeSpan CommandMaxAge = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ConfirmMaxAge = TimeSpan.FromMinutes(3);
    /// <summary>A proposal must have been on screen at least this long before a typed or spoken "do it" counts for it.</summary>
    public static readonly TimeSpan MinimumSeen = TimeSpan.FromSeconds(1.5);

    /// <summary>Why a queued web command shouldn't run now, or null when it's fine.</summary>
    public static string? StaleRemote(bool isConfirm, DateTimeOffset sentAt, DateTimeOffset now)
    {
        var age = now - sentAt;
        var limit = isConfirm ? ConfirmMaxAge : CommandMaxAge;
        if (age <= limit) return null;
        var ago = age.TotalHours >= 1 ? $"{(int)age.TotalHours} h {age.Minutes} min" : $"{(int)age.TotalMinutes} min";
        return isConfirm
            ? $"Not done: that go-ahead was sent {ago} ago, so it may not be for what's waiting now. Look again and confirm if you still want it."
            : $"Not run: it was sent {ago} ago while the desktop was unavailable. Send it again if you still want it.";
    }

    /// <summary>True when the proposal now waiting was already there when the confirmation was given.</summary>
    public static bool ConfirmsWhatWasSeen(DateTimeOffset proposedAt, DateTimeOffset confirmedAt, bool remote) =>
        remote ? proposedAt <= confirmedAt : proposedAt <= confirmedAt - MinimumSeen;

    /// <summary>
    /// True when a bare "do it" must not run the waiting decision because a Guardian proposal (approved with its own Apply
    /// button, such as the weekly plan) was put on screen after it: that newer proposal is what the user is looking at.
    /// </summary>
    public static bool NewerProposalOnScreen(DateTimeOffset pendingProposedAt, bool proposalShowing, DateTimeOffset proposalShownAt) =>
        proposalShowing && proposalShownAt > pendingProposedAt;
}
