using Nekomata.Core.Guardian.Commands;
using Nekomata.Core.Guardian.Desktop;
using Xunit;

namespace Nekomata.Tests;

public sealed class CommandAuthorityTests
{
    [Theory]
    [InlineData("restore all Guardian data")]
    [InlineData("forget that the VPN code is 1234")]
    [InlineData("autopilot off")]
    [InlineData("send approved Teams responses")]
    public void Desk_only_commands_are_refused_from_the_web(string typed)
    {
        var intent = GuardianCommandParser.Parse(typed).Intent;
        Assert.Contains(intent, CommandAuthority.DeskOnly);
        Assert.Equal(CommandAuthority.DeskOnlyMessage, CommandAuthority.Refuse(intent, remote: true, aiRouted: false));
        Assert.Null(CommandAuthority.Refuse(intent, remote: false, aiRouted: false));   // typed at the desk: unchanged
    }

    [Theory]
    [InlineData(GuardianCommandIntent.CreateProtocol)]
    [InlineData(GuardianCommandIntent.DeleteProtocol)]
    [InlineData(GuardianCommandIntent.ResetLearning)]
    [InlineData(GuardianCommandIntent.Desktop)]
    [InlineData(GuardianCommandIntent.UndoLastAction)]
    [InlineData(GuardianCommandIntent.SendAnticipatedActions)]
    [InlineData(GuardianCommandIntent.ApproveAnticipatedActions)]
    [InlineData(GuardianCommandIntent.CancelDraftAndCloseLoop)]
    public void Web_refuses_each_desk_only_intent(GuardianCommandIntent intent) =>
        Assert.NotNull(CommandAuthority.Refuse(intent, remote: true, aiRouted: false));

    [Theory]
    [InlineData(GuardianCommandIntent.ConfirmPending)]
    [InlineData(GuardianCommandIntent.ApproveIt)]
    [InlineData(GuardianCommandIntent.DeclineIt)]
    [InlineData(GuardianCommandIntent.DelegateTask)]
    [InlineData(GuardianCommandIntent.ForgetFact)]
    [InlineData(GuardianCommandIntent.SendAnticipatedActions)]
    public void The_ai_router_cannot_choose_a_go_ahead_or_destructive_change(GuardianCommandIntent intent)
    {
        Assert.Equal(CommandAuthority.ExplicitOnlyMessage, CommandAuthority.Refuse(intent, remote: false, aiRouted: true));
        Assert.Null(CommandAuthority.Refuse(intent, remote: false, aiRouted: false));   // said in so many words: unchanged
    }

    [Theory]
    [InlineData(GuardianCommandIntent.MorningBrief)]
    [InlineData(GuardianCommandIntent.Music)]
    [InlineData(GuardianCommandIntent.RememberFact)]
    public void Everyday_commands_are_unchanged(GuardianCommandIntent intent)
    {
        Assert.Null(CommandAuthority.Refuse(intent, remote: false, aiRouted: false));
        Assert.Null(CommandAuthority.Refuse(intent, remote: false, aiRouted: true));
        Assert.Null(CommandAuthority.Refuse(intent, remote: true, aiRouted: false));
    }

    [Fact]
    public void The_web_do_it_button_still_works()
    {
        // "Do it" from the web stays allowed: CommandSafety already limits it to what was showing, and not stale.
        Assert.Null(CommandAuthority.Refuse(GuardianCommandIntent.ConfirmPending, remote: true, aiRouted: false));
    }

    [Fact]
    public void Desk_only_from_the_web_and_ai_routed_gives_the_desk_message() =>
        Assert.Equal(CommandAuthority.DeskOnlyMessage, CommandAuthority.Refuse(GuardianCommandIntent.ForgetFact, remote: true, aiRouted: true));
}
