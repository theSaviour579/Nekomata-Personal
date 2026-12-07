using Nekomata.Core.Documents;
using Nekomata.Core.Planning;
using Xunit;

namespace Nekomata.Tests;

public sealed class LeaveHandoverTests
{
    private static readonly DateTime Today = new(2026, 11, 4); // Wednesday

    private static LeaveHandover.CalendarItem AllDay(string subject, DateTime first, int days, string showAs = "free") =>
        new(subject, first, first.AddDays(days), true, showAs);

    [Fact]
    public void Merges_leave_across_a_weekend_and_ignores_bank_holidays_and_other_all_day_events()
    {
        var periods = LeaveHandover.Detect(new[]
        {
            AllDay("Annual leave", new DateTime(2026, 11, 12), 2),   // Thu-Fri
            AllDay("Annual Leave", new DateTime(2026, 11, 16), 1),   // Mon
            AllDay("Bank holiday", new DateTime(2026, 12, 25), 1),
            AllDay("Office move week", new DateTime(2026, 11, 23), 5),
            AllDay("Dentist", new DateTime(2026, 11, 26), 1, "oof"),
        }, Today);
        Assert.Equal(2, periods.Count);
        Assert.Equal((new DateTime(2026, 11, 12), new DateTime(2026, 11, 16)), (periods[0].First, periods[0].Last));
        Assert.Equal(new DateTime(2026, 11, 17), periods[0].Back);
        Assert.Equal("Thu 12 Nov to Mon 16 Nov", periods[0].Range);
        Assert.Equal(new DateTime(2026, 11, 26), periods[1].First); // out of office all day counts
    }

    [Fact]
    public void Prompts_within_three_working_days()
    {
        var p = new LeaveHandover.Period(new DateTime(2026, 11, 9), new DateTime(2026, 11, 13), "Holiday");
        Assert.True(LeaveHandover.PromptDue(p, new DateTime(2026, 11, 4)));   // Wed: Thu, Fri, Mon = 3
        Assert.False(LeaveHandover.PromptDue(p, new DateTime(2026, 11, 3)));  // Tue: 4
        Assert.False(LeaveHandover.PromptDue(p, new DateTime(2026, 11, 9)));  // started
    }

    [Fact]
    public void Document_has_the_sections_and_blanks()
    {
        var leave = new LeaveHandover.Period(new DateTime(2026, 11, 9), new DateTime(2026, 11, 13), "Holiday");
        var doc = LeaveHandover.Document(new(leave, "Alex",
            [new("Renewal pack to Rebecca", new DateTime(2026, 11, 11), "a promise")],
            [new("Supplier review", new DateTime(2026, 11, 10, 14, 0, 0))],
            [new("Barcode scanning", Note: "40% · next: pilot in the office")], [], []));
        var text = LeaveHandover.PlainText(doc);
        Assert.Contains("Away Mon 9 Nov to Fri 13 Nov · back Mon 16 Nov", text);
        Assert.Contains("• Renewal pack to Rebecca · Wed 11 Nov · a promise · Covered by: ______", text);
        Assert.Contains("• Supplier review · Tue 10 Nov 14:00 · Decline / someone to attend: ______", text);
        Assert.Contains("WAITING ON OTHERS\nNothing outstanding.", text.Replace("\r", ""));
        Assert.Contains("☐ Out-of-office reply set", text);
    }
}

public sealed class LeaveHandoverParseTests
{
    [Theory]
    [InlineData("prepare my handover")]
    [InlineData("Handover")]
    public void Parses(string text) =>
        Assert.Equal(Nekomata.Core.Guardian.Commands.GuardianCommandIntent.LeaveHandover, Nekomata.Core.Guardian.Commands.GuardianCommandParser.Parse(text).Intent);
}

public sealed class BackFromLeaveTests
{
    [Fact]
    public void Finds_the_leave_just_ended()
    {
        var leave = new LeaveHandover.Period(new DateTime(2026, 11, 9), new DateTime(2026, 11, 13), "Holiday");
        Assert.Equal(leave, LeaveHandover.JustBack([leave], new DateTime(2026, 11, 16)));
        Assert.Null(LeaveHandover.JustBack([leave], new DateTime(2026, 11, 17)));
        Assert.Equal(new DateTime(2026, 11, 6), LeaveHandover.PreviousWorkingDay(leave.First));

    }
}

public sealed class BackFromLeaveParseTests
{
    [Theory]
    [InlineData("while I was away")]
    [InlineData("I'm back from holiday")]
    public void Parses(string text) =>
        Assert.Equal(Nekomata.Core.Guardian.Commands.GuardianCommandIntent.BackFromLeave, Nekomata.Core.Guardian.Commands.GuardianCommandParser.Parse(text).Intent);
}
