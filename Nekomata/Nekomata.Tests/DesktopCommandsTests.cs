using Nekomata.Core.Guardian;
using Nekomata.Core.Guardian.Commands;
using Nekomata.Core.Guardian.Desktop;
using Xunit;

namespace Nekomata.Tests;

public sealed class DesktopCommandsTests
{
    [Theory]
    [InlineData("Launch Visual Studio", DesktopCommands.OpenApp, "Visual Studio")]
    [InlineData("guardian, fire up teams", DesktopCommands.OpenApp, "teams")]
    [InlineData("Bring Outlook to the front.", DesktopCommands.Focus, "Outlook")]
    [InlineData("switch to Teams", DesktopCommands.Focus, "Teams")]
    [InlineData("Put Teams on the right and Visual Studio on the left", DesktopCommands.Arrange, "right:Teams|left:Visual Studio")]
    [InlineData("put outlook on the left", DesktopCommands.Arrange, "left:outlook")]
    [InlineData("Turn the volume down", DesktopCommands.Volume, "-10")]
    [InlineData("pc volume up", DesktopCommands.Volume, "+10")]
    [InlineData("set pc volume to 30", DesktopCommands.Volume, "30")]
    [InlineData("mute the pc", DesktopCommands.Volume, "mute")]
    [InlineData("unmute the pc", DesktopCommands.Volume, "unmute")]
    [InlineData("Find that document I was working on yesterday.", DesktopCommands.Recent, "document|yesterday")]
    [InlineData("find the budget spreadsheet i was editing on tuesday", DesktopCommands.Recent, "budget spreadsheet|on tuesday")]
    [InlineData("recent documents", DesktopCommands.Recent, "|")]
    [InlineData("open the folder containing this file", DesktopCommands.OpenFolder, "")]
    public void Parses(string text, string operation, string detail)
    {
        var m = GuardianCommandParser.Parse(text);
        Assert.Equal(GuardianCommandIntent.Desktop, m.Intent);
        Assert.Equal(operation, m.Argument);
        Assert.Equal(detail, m.Detail);
    }

    [Fact]
    public void Open_file_by_number_and_existing_commands_untouched()
    {
        var m = GuardianCommandParser.Parse("open file 2");
        Assert.Equal((GuardianCommandIntent.Desktop, DesktopCommands.OpenRecent, 2), (m.Intent, m.Argument, m.Minutes));
        Assert.Equal(GuardianCommandIntent.Music, GuardianCommandParser.Parse("volume up").Intent);
        Assert.Equal(GuardianCommandIntent.QuietMode, GuardianCommandParser.Parse("mute").Intent); // bare "mute" stays Guardian's quiet mode
        Assert.Equal(GuardianCommandIntent.RunProtocol, GuardianCommandParser.Parse("run the morning protocol").Intent);
        Assert.Equal(GuardianCommandIntent.OpenEntity, GuardianCommandParser.Parse("open Visual Studio").Intent); // apps resolved by the handler
    }

    [Fact]
    public void Matches_apps_by_alias_and_name()
    {
        string[] installed = ["Visual Studio 2022", "Visual Studio Code", "Microsoft Teams", "Outlook (new)", "Excel", "Uninstall Excel Helper", "Google Chrome"];
        Assert.Equal("Visual Studio 2022", AppMatcher.Best("visual studio", installed));
        Assert.Equal("Visual Studio Code", AppMatcher.Best("vs code", installed));
        Assert.Equal("Microsoft Teams", AppMatcher.Best("Teams", installed));
        Assert.Equal("Outlook (new)", AppMatcher.Best("outlook", installed));
        Assert.Equal("Google Chrome", AppMatcher.Best("chrome", installed));
        Assert.Null(AppMatcher.Best("photoshop", installed));
        Assert.Equal("devenv", AppMatcher.Best("Visual Studio", ["devenv", "ms-teams", "OUTLOOK"]));
        Assert.Equal("ms-teams", AppMatcher.Best("teams", ["devenv", "ms-teams", "OUTLOOK"]));
    }

    [Fact]
    public void Describes_files_and_days()
    {
        var (words, ext) = DesktopCommands.DescribeFile("budget spreadsheet");
        Assert.Equal(new[] { "budget" }, words);
        Assert.Contains("xlsx", ext);
        var thursday = new DateTime(2026, 10, 29, 15, 0, 0);
        Assert.Equal((new DateTime(2026, 10, 28), new DateTime(2026, 10, 29)), DesktopCommands.When("yesterday", thursday));
        Assert.Equal((new DateTime(2026, 10, 27), new DateTime(2026, 10, 28)), DesktopCommands.When("on tuesday", thursday));
        Assert.Equal((new DateTime(2026, 10, 22), new DateTime(2026, 10, 23)), DesktopCommands.When("on thursday", thursday));
        Assert.Equal((new DateTime(2026, 10, 19), new DateTime(2026, 10, 26)), DesktopCommands.When("last week", thursday));
        Assert.Null(DesktopCommands.When("", thursday));
    }

    [Theory]
    [InlineData("I'm starting work", "morning")]
    [InlineData("Guardian, I need to concentrate.", "focus")]
    [InlineData("I'm going into a meeting", "meeting")]
    [InlineData("I'm back", "back")]
    [InlineData("I'm finishing for today", "end of day")]
    [InlineData("Get my development environment ready", "development")]
    public void Scene_phrases_run_protocols(string text, string protocol)
    {
        var m = GuardianCommandParser.Parse(text);
        Assert.Equal((GuardianCommandIntent.RunProtocol, protocol), (m.Intent, m.Argument));
        Assert.NotNull(Protocols.Find(protocol, []));
    }
}

public sealed class CommandSafetyTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Stale_remote_commands_are_refused()
    {
        Assert.Null(CommandSafety.StaleRemote(false, Now.AddMinutes(-5), Now));
        Assert.StartsWith("Not run: it was sent 14 h 0 min ago", CommandSafety.StaleRemote(false, Now.AddHours(-14), Now));
        Assert.Null(CommandSafety.StaleRemote(true, Now.AddMinutes(-2), Now));
        Assert.StartsWith("Not done: that go-ahead was sent 5 min ago", CommandSafety.StaleRemote(true, Now.AddMinutes(-5), Now));
    }

    [Fact]
    public void Do_it_only_approves_what_was_already_showing()
    {
        Assert.True(CommandSafety.ConfirmsWhatWasSeen(Now.AddSeconds(-30), Now, remote: false));
        Assert.False(CommandSafety.ConfirmsWhatWasSeen(Now.AddMilliseconds(-300), Now, remote: false));   // replaced a moment ago
        Assert.True(CommandSafety.ConfirmsWhatWasSeen(Now.AddMinutes(-1), Now, remote: true));
        Assert.False(CommandSafety.ConfirmsWhatWasSeen(Now.AddSeconds(5), Now, remote: true));             // proposed after the web sent "do it"
    }
}
