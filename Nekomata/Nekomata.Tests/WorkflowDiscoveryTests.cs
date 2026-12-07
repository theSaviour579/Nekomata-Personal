using Nekomata.Core.Guardian.Learning;
using Xunit;

namespace Nekomata.Tests;

public sealed class WorkflowDiscoveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);

    private static IEnumerable<WorkflowDiscovery.Step> Day(int daysAgo, double hour, params string[] commands) =>
        commands.Select((c, i) => new WorkflowDiscovery.Step(Now.Date.AddDays(-daysAgo).AddHours(hour).AddMinutes(i * 3), c));

    private static readonly string[] Morning = ["open outlook", "open teams", "desk report", "brief me"];

    [Fact]
    public void Same_order_on_three_days_is_suggested_as_the_longest_run()
    {
        var history = Day(1, 8.5, Morning).Concat(Day(2, 8.6, Morning)).Concat(Day(5, 8.4, Morning)).ToList();
        var s = WorkflowDiscovery.Suggest(history, Now, [], []);
        Assert.NotNull(s);
        Assert.Equal(Morning, s!.Steps);
        Assert.Equal("my start", s.Name);
        Assert.StartsWith("You did these in this order on 3 days", s.Why);
    }

    [Fact]
    public void Two_days_gaps_existing_protocols_and_declines_are_not_suggested()
    {
        var twoDays = Day(1, 9, Morning).Concat(Day(2, 9, Morning)).ToList();
        Assert.Null(WorkflowDiscovery.Suggest(twoDays, Now, [], []));

        var spread = Enumerable.Range(1, 3).SelectMany(d => Morning.Select((c, i) =>
            new WorkflowDiscovery.Step(Now.Date.AddDays(-d).AddHours(9 + i), c))).ToList();      // an hour between each: not a routine
        Assert.Null(WorkflowDiscovery.Suggest(spread, Now, [], []));

        var three = Day(1, 9, Morning).Concat(Day(2, 9, Morning)).Concat(Day(3, 9, Morning)).ToList();
        Assert.Null(WorkflowDiscovery.Suggest(three, Now, [["Open Outlook", "open teams", "desk report", "brief me", "week ahead"]], []));
        var declined = WorkflowDiscovery.Suggest(three, Now, [], [])!.Key;
        var next = WorkflowDiscovery.Suggest(three, Now, [], [declined]);
        Assert.NotNull(next);                                       // a shorter part may still be offered…
        Assert.Equal(3, next!.Steps.Count);
    }

    [Fact]
    public void Old_history_is_ignored()
    {
        var old = Day(30, 9, Morning).Concat(Day(31, 9, Morning)).Concat(Day(32, 9, Morning)).ToList();
        Assert.Null(WorkflowDiscovery.Suggest(old, Now, [], []));
    }
}
