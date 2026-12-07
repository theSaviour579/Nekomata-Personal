using Nekomata.Core.Guardian.Commands;

namespace Nekomata.Core.Guardian.Desktop;

/// <summary>
/// Who may start which command. Two narrow, fail-closed rules on top of <see cref="CommandSafety"/>:
/// <list type="bullet">
/// <item>From the web ("Your PC" page) nothing may change Guardian's own memory, routines, learning or autonomy, restore
/// its data, control the unattended PC, undo, or send prepared messages. Those are done at the desk.</item>
/// <item>The AI router may never be the one to choose a go-ahead, an approval, a destructive change or a send: those run
/// only when the user's own words are recognised by the parser.</item>
/// </list>
/// Everything else (questions, reports, drafts, the web "Do it" button behind its own confirm) is unchanged.
/// Pure, so it's tested.
/// </summary>
public static class CommandAuthority
{
    /// <summary>Commands that only run when typed or said at the desk, never from the web.</summary>
    public static readonly IReadOnlySet<GuardianCommandIntent> DeskOnly = new HashSet<GuardianCommandIntent>
    {
        GuardianCommandIntent.ForgetFact,
        GuardianCommandIntent.CreateProtocol,
        GuardianCommandIntent.DeleteProtocol,
        GuardianCommandIntent.AutopilotToggle,
        GuardianCommandIntent.ResetLearning,
        GuardianCommandIntent.ResetSuggestions,
        GuardianCommandIntent.StopQuietening,
        GuardianCommandIntent.BargeInToggle,
        GuardianCommandIntent.Desktop,
        GuardianCommandIntent.UndoLastAction,
        GuardianCommandIntent.ApproveAnticipatedActions,
        GuardianCommandIntent.SendAnticipatedActions,
        GuardianCommandIntent.CancelDraftAndCloseLoop,
        GuardianCommandIntent.EnableMeetingFollowThrough,
    };

    /// <summary>Commands the AI router may never pick: they run only when the parser recognises the user's own words.</summary>
    public static readonly IReadOnlySet<GuardianCommandIntent> ExplicitOnly = new HashSet<GuardianCommandIntent>
    {
        GuardianCommandIntent.ConfirmPending,
        GuardianCommandIntent.ApproveIt,
        GuardianCommandIntent.DeclineIt,
        GuardianCommandIntent.DelegateTask,
        GuardianCommandIntent.NeglectCorrection,
        GuardianCommandIntent.ForgetFact,
        GuardianCommandIntent.CreateProtocol,
        GuardianCommandIntent.DeleteProtocol,
        GuardianCommandIntent.AutopilotToggle,
        GuardianCommandIntent.ResetLearning,
        GuardianCommandIntent.ResetSuggestions,
        GuardianCommandIntent.StopQuietening,
        GuardianCommandIntent.UndoLastAction,
        GuardianCommandIntent.ApproveAnticipatedActions,
        GuardianCommandIntent.SendAnticipatedActions,
        GuardianCommandIntent.CancelDraftAndCloseLoop,
    };

    public const string DeskOnlyMessage =
        "Not done from the web: that changes Guardian itself or acts on the PC, so it's only done at the desk. Ask me there.";

    public const string ExplicitOnlyMessage =
        "I didn't act on that: it looked like a go-ahead, an approval or a change I only make when you say it in so many words. " +
        "Say the command itself if that's what you meant.";

    public const string RemoteSendMessage =
        "Not done from the web: approving or sending prepared messages, and closing loops, are only done at the desk.";

    /// <summary>Why this command must not run now, or null when it may.</summary>
    /// <param name="intent">What the command was understood as.</param>
    /// <param name="remote">It came from the web app (the "Your PC" page or a Planner action).</param>
    /// <param name="aiRouted">The AI router (or a learned AI route) chose it, not the parser reading the user's words.</param>
    public static string? Refuse(GuardianCommandIntent intent, bool remote, bool aiRouted)
    {
        if (remote && DeskOnly.Contains(intent)) return DeskOnlyMessage;
        if (aiRouted && ExplicitOnly.Contains(intent)) return ExplicitOnlyMessage;
        return null;
    }
}
