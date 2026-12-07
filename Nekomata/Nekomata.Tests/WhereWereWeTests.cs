using Nekomata.Core.Guardian;
using Nekomata.Core.Guardian.Commands;
using Xunit;

namespace Nekomata.Tests;

public sealed class WhereWereWeTests
{
    [Fact]
    public void Active_mission_comes_first_and_hides_now()
    {
        var lines = WhereWereWe.Lines(new(ActiveMission: "Renewal pack", ActiveElapsed: TimeSpan.FromMinutes(22),
            NowTitle: "Renewal pack", NowKind: "focus block", NextTime: "15:30", NextTitle: "Catchup"));
        Assert.Equal(new[] { "You're on Renewal pack, 22 min in.", "Next: 15:30 Catchup." }, lines);
    }

    [Fact]
    public void Held_mission_says_what_is_left()
    {
        var last = WhereWereWe.FromNarrative("Barcode scanning notes deferred after 20 minutes; 25 predicted minutes remain.", "Deferred",
            new DateTime(2026, 10, 29, 13, 5, 0));
        Assert.NotNull(last);
        var lines = WhereWereWe.Lines(new(Last: last));
        Assert.Equal("You put Barcode scanning notes on hold at 13:05, with about 25 min left.", lines[0]);
    }

    [Fact]
    public void Finished_mission_and_last_question_with_gist()
    {
        var last = WhereWereWe.FromNarrative("Travel to warehouse completed in 60m against a 60m predicted calendar requirement.", "Successful",
            new DateTime(2026, 10, 29, 12, 0, 0));
        var lines = WhereWereWe.Lines(new(Last: last, LastAsked: "who's on the service desk this afternoon?",
            LastAskedAt: new DateTime(2026, 10, 29, 11, 40, 0),
            LastAnswer: "SERVICE DESK\nRhys and Sam are on until 17:00. Kev is out.", NowTitle: "Nothing scheduled right now", NowKind: "Free time"));
        Assert.Equal("You finished Travel to warehouse at 12:00.", lines[0]);
        Assert.Equal("At 11:40 you asked me: \"who's on the service desk this afternoon?\". I said: Rhys and Sam are on until 17:00.", lines[1]);
        Assert.Equal("Now: Nothing scheduled right now (free time).", lines[2]);
    }

    [Theory]
    [InlineData("Where were we?")]
    [InlineData("where was I")]
    [InlineData("what was I doing?")]
    public void Parses(string text) => Assert.Equal(GuardianCommandIntent.WhereWereWe, GuardianCommandParser.Parse(text).Intent);
}
