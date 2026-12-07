using Nekomata.Core.Guardian.Commands;
using Nekomata.Core.Guardian.Context;
using Nekomata.Core.Guardian.Desktop;
using Xunit;

namespace Nekomata.Tests;

public sealed class ContextThreadTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 10, 0, 0, TimeSpan.Zero);

    private static Subject Ticket(int id, string label, int minutesAgo = 1) =>
        Subject.Create(SubjectKind.Ticket, $"halo:{id}", label, "", Now.AddMinutes(-minutesAgo), "halo", ticketId: id);

    private static Subject Screen(string title, string summary, int minutesAgo = 1, double secondsAgo = 0) =>
        Subject.Create(SubjectKind.Screen, $"screen:{title}", title, summary, Now.AddMinutes(-minutesAgo).AddSeconds(-secondsAgo), "this", windowTitle: title);

    [Fact]
    public void Nothing_recent_means_ask_not_guess()
    {
        var thread = new ContextThread();
        var r = thread.Resolve("have we had this before", Now);
        Assert.False(r.Resolved);
        Assert.Contains("not sure what you mean", r.Question);
    }

    [Fact]
    public void Expired_context_is_not_used()
    {
        var thread = new ContextThread();
        thread.Push(Ticket(5047, "Printer jams", minutesAgo: 25));
        Assert.Null(thread.Current(Now));
        Assert.False(thread.Resolve("get everything ready to investigate it", Now).Resolved);
    }

    [Fact]
    public void Most_recent_subject_wins_and_nouns_narrow_it()
    {
        var thread = new ContextThread();
        thread.Push(Ticket(5047, "Printer jams", minutesAgo: 6));
        thread.Push(Subject.Create(SubjectKind.Document, "doc:budget", "Budget.xlsx", "", Now.AddMinutes(-2), "recent"));
        Assert.Equal(SubjectKind.Document, thread.Resolve("have we had this before", Now).Subject!.Kind);
        Assert.Equal(5047, thread.Resolve("get everything ready to investigate this ticket", Now).Subject!.TicketId);
        var noTask = thread.Resolve("I'll do this task tomorrow", Now);
        Assert.False(noTask.Resolved);
        Assert.Contains("recent task", noTask.Question);
    }

    [Fact]
    public void Two_different_things_moments_apart_is_ambiguous()
    {
        var thread = new ContextThread();
        thread.Push(Ticket(5047, "Printer jams", minutesAgo: 1));
        thread.Push(Screen("VPN error - Outlook", "VPN drops for remote users", minutesAgo: 0, secondsAgo: 20));
        var r = thread.Resolve("have we had this before", Now);
        Assert.False(r.Resolved);
        Assert.StartsWith("Do you mean what you were looking at (VPN error - Outlook) or #5047 (Printer jams)?", r.Question);
    }

    [Fact]
    public void Changing_windows_after_looking_asks_which()
    {
        var thread = new ContextThread();
        thread.Push(Screen("VPN error - Outlook", "VPN drops", minutesAgo: 3));
        var moved = thread.Resolve("have we had this before", Now, windowNow: "Budget.xlsx - Excel", windowChangedAt: Now.AddMinutes(-1));
        Assert.False(moved.Resolved);
        Assert.Contains("the window you're in now (Budget.xlsx - Excel)", moved.Question);
        var same = thread.Resolve("have we had this before", Now, windowNow: "VPN error - Outlook", windowChangedAt: Now.AddMinutes(-1));
        Assert.True(same.Resolved);
    }

    [Fact]
    public void Privacy_no_addresses_numbers_or_long_text_kept()
    {
        var s = Subject.Create(SubjectKind.Screen, "screen:x", "Re: VPN - jo.bloggs@trycare.co.uk",
            "Jo on 07700 900123 says the VPN drops every hour; account 12345678. " + new string('x', 400), Now, "this");
        Assert.True(s.Summary.Length <= Subject.MaxSummary);
        Assert.DoesNotContain(s.Keywords, k => k.Contains('@') || k.Contains("07700") || k == "12345678" || k.Contains("bloggs@"));
        Assert.Contains("vpn", s.Keywords);
        Assert.Contains("drops", s.Keywords);
    }

    [Fact]
    public void Parses_follow_ups()
    {
        (string, string)[] cases =
        [
            ("What am I working on?", ContextCommands.WorkingOn),
            ("Have we had this before?", ContextCommands.SeenBefore),
            ("have we encountered this before", ContextCommands.SeenBefore),
            ("is this a known issue", ContextCommands.SeenBefore),
            ("Find the documentation for this", ContextCommands.Docs),
            ("Get everything ready so I can investigate it", ContextCommands.Prepare),
            ("help me get this finished", ContextCommands.Prepare),
            ("Actually, I'll do it tomorrow.", ContextCommands.Defer),
            ("park this until monday", ContextCommands.Defer),
        ];
        foreach (var (text, op) in cases)
        {
            var m = GuardianCommandParser.Parse(text);
            Assert.True(m.Intent == GuardianCommandIntent.ContextFollowUp && m.Argument == op, $"{text} → {m.Intent}/{m.Argument}");
        }
        Assert.Equal("monday", GuardianCommandParser.Parse("park this until monday").Detail);
        Assert.Equal(GuardianCommandIntent.ScreenThis, GuardianCommandParser.Parse("summarise this").Intent);  // "This" itself unchanged
        Assert.Equal(GuardianCommandIntent.ConfirmPending, GuardianCommandParser.Parse("do it").Intent);
    }

    [Fact]
    public void Investigation_plan_and_card_match()
    {
        var t = Ticket(5047, "Printer jams");
        var steps = ContextPlans.Investigate(t, ["open edge", "have we had this before"]);
        Assert.Equal(new[] { "have we had this before", "open edge" }, steps);
        Assert.Equal("search mail, Teams and notes for anything like it", ContextPlans.Explain(steps[0]));
    }

    [Fact]
    public void Deferring_keeps_the_subject()
    {
        var t = Subject.Create(SubjectKind.Ticket, "halo:5047", "Printer jams", "Replaced the fuser; still jamming on tray 2", Now, "halo", ticketId: 5047);
        var d = ContextPlans.Defer(t, Now.Date.AddDays(1).AddHours(17), Now);
        Assert.Equal("Investigate #5047: Printer jams", d.Title);
        Assert.Contains("Where it had got to: Replaced the fuser; still jamming on tray 2", d.Description);
        Assert.Contains("I'll do it tomorrow", d.Description);
        Assert.Contains("Reference: #5047.", d.Description);
    }

    [Fact]
    public void A_deferral_replacing_another_proposal_needs_a_fresh_yes()
    {
        // Another proposal was showing; the deferral card replaced it 0.3 s before "do it": not confirmed.
        Assert.False(CommandSafety.ConfirmsWhatWasSeen(Now.AddMilliseconds(-300), Now, remote: false));
        Assert.True(CommandSafety.ConfirmsWhatWasSeen(Now.AddSeconds(-4), Now, remote: false));
    }

    [Fact]
    public void Working_on_separates_facts_from_guesses()
    {
        var recent = new[] { Ticket(5047, "Printer jams", minutesAgo: 4) };
        var both = WorkingOn.Describe(new("Renewal pack", TimeSpan.FromMinutes(22), "Focus · Renewal pack", Now.Date.AddHours(11), "Excel: Renewals.xlsx", recent, Now));
        Assert.StartsWith("WHAT I KNOW\n• Focus session: Renewal pack, 22 min in\n• Calendar: Focus · Renewal pack until 11:00", both.Replace("\r", ""));
        Assert.Contains("WHAT ELSE I CAN SEE (a guess, not certain)\n• You're in Excel: Renewals.xlsx\n• 4 min ago we looked at #5047 (Printer jams)", both.Replace("\r", ""));
        var guessOnly = WorkingOn.Describe(new(null, TimeSpan.Zero, null, null, "Outlook: Inbox", [], Now));
        Assert.StartsWith("MY BEST GUESS", guessOnly);
        Assert.StartsWith("I can't tell", WorkingOn.Describe(new(null, TimeSpan.Zero, null, null, null, [], Now)));
    }
}
