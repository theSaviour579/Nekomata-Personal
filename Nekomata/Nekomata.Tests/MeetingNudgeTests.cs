using Nekomata.Core.Guardian.Anticipation;
using Nekomata.Integrations.MicrosoftGraph.Models;
using Xunit;

namespace Nekomata.Tests;

public sealed class MeetingNudgeTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 9, 58, 0, TimeSpan.Zero);

    private static CalendarEvent M(string id, int startInMinutes, string url = "https://teams.microsoft.com/l/x", string response = "accepted",
        string body = "") => new()
    {
        Id = id, Subject = "Catchup", Start = Now.AddMinutes(startInMinutes), End = Now.AddMinutes(startInMinutes + 30),
        Attendees = ["rebecca@example.com"], OnlineMeetingUrl = url, ResponseStatus = response, BodyPreview = body
    };

    [Fact]
    public void Two_minutes_before_then_late_once()
    {
        var shown = new HashSet<string>();
        var soon = MeetingNudge.Next([M("a", 2)], Now, shown, onCall: false, awayAtLocation: false);
        Assert.Equal(MeetingNudge.Kind.Soon, soon!.Kind);
        Assert.Equal("Catchup in 2 min", MeetingNudge.Headline(soon, Now, "Catchup"));
        shown.Add(soon.Key);
        Assert.Null(MeetingNudge.Next([M("a", 2)], Now, shown, false, false));

        var late = MeetingNudge.Next([M("a", -3)], Now, shown, false, false);
        Assert.Equal(MeetingNudge.Kind.Late, late!.Kind);
        Assert.Equal("Catchup started 3 min ago", MeetingNudge.Headline(late, Now, "Catchup"));
    }

    [Fact]
    public void Quiet_on_a_call_for_declined_own_blocks_and_in_person_lateness()
    {
        var none = new HashSet<string>();
        Assert.Null(MeetingNudge.Next([M("a", 2)], Now, none, onCall: true, awayAtLocation: false));
        Assert.Null(MeetingNudge.Next([M("a", 2, response: "declined")], Now, none, false, false));
        Assert.Null(MeetingNudge.Next([M("a", 2, body: "NEKOMATA:FOCUS")], Now, none, false, false));
        Assert.Null(MeetingNudge.Next([M("a", -3, url: "")], Now, none, false, false));
        Assert.Null(MeetingNudge.Next([M("a", -3)], Now, none, false, awayAtLocation: true));
        Assert.Null(MeetingNudge.Next([M("a", 10)], Now, none, false, false));
    }
}
