using Nekomata.Core.Guardian.Anticipation;
using Xunit;

namespace Nekomata.Tests;

public sealed class WeekAheadTests
{
    private static readonly DateTime Monday = new(2026, 11, 2);
    private static readonly string[] Team = ["a@example.co.uk", "b@example.co.uk"];

    private static WeekAhead.Inputs Inputs(IReadOnlyList<WeekAhead.Meeting>? meetings = null, IReadOnlyList<WeekAhead.Dated>? tasks = null) =>
        new(Monday, TimeSpan.FromHours(9), TimeSpan.FromHours(17), meetings ?? [], tasks ?? [], [], OwnDomain: "example.co.uk");

    [Fact]
    public void Flags_back_to_back_external_meeting_and_thin_day()
    {
        var tue = Monday.AddDays(1);
        var meetings = new List<WeekAhead.Meeting>
        {
            new("Team call", tue.AddHours(9), tue.AddHours(12), Team),
            new("Supplier review", tue.AddHours(12), tue.AddHours(13), ["rep@supplier.com", "a@example.co.uk"]),
            new("Board prep", tue.AddHours(13), tue.AddHours(16.5), Team),
        };
        var risks = WeekAhead.Scan(Inputs(meetings));
        Assert.Contains(risks, r => r.What.StartsWith("Tue is nearly all meetings: 30 min free"));
        Assert.Contains(risks, r => r.What.StartsWith("Supplier review (Tue 12:00, external people) has no prep time"));
        Assert.DoesNotContain(risks, r => r.What.StartsWith("Team call"));
    }

    [Fact]
    public void Tasks_due_in_the_window()
    {
        var risks = WeekAhead.Scan(Inputs(tasks: [new("Quarterly pack", Monday.AddDays(3)), new("Next month", Monday.AddDays(20))]));
        Assert.Contains(risks, r => r.What == "Quarterly pack is due Thu");
        Assert.DoesNotContain(risks, r => r.What.StartsWith("Next month"));
    }

    [Fact]
    public void Free_minutes_merge_overlaps() =>
        Assert.Equal(240, WeekAhead.FreeMinutes(
            [new("a", Monday.AddHours(9), Monday.AddHours(11), Team), new("b", Monday.AddHours(10), Monday.AddHours(13), Team)],
            Monday.AddHours(9), Monday.AddHours(17)));

    [Fact]
    public void Empty_week_says_so() =>
        Assert.Contains("Nothing stands out", WeekAhead.Text(WeekAhead.Scan(Inputs()), Monday));
}

public sealed class WeekAheadParseTests
{
    [Theory]
    [InlineData("week ahead")]
    [InlineData("What's next week looking like?")]
    public void Parses(string text) =>
        Assert.Equal(Nekomata.Core.Guardian.Commands.GuardianCommandIntent.WeekAhead, Nekomata.Core.Guardian.Commands.GuardianCommandParser.Parse(text).Intent);
}
