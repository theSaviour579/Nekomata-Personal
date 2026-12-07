using Nekomata.Core.Guardian;
using Nekomata.Models.Guardian;
using Xunit;

namespace Nekomata.Tests;

public sealed class AttentionNoiseTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);

    private static WorkdayEvent E(string type, string source, bool? shown = null, string outcome = "", int daysAgo = 1) => new()
    {
        EventType = type, Category = source, Outcome = outcome, OccurredAt = Now.AddDays(-daysAgo),
        Metadata = shown is null ? "{}" : $"{{\"Route\":\"Immediate\",\"Shown\":{shown.Value.ToString().ToLowerInvariant()}}}"
    };

    [Fact]
    public void Quietens_a_source_shown_often_and_never_opened()
    {
        var events = Enumerable.Range(0, 9).Select(_ => E("AttentionRequired", "Teams", true))
            .Concat(Enumerable.Range(0, 9).Select(_ => E("AttentionRequired", "Email", true)))
            .Append(E("AttentionOpened", "Email"))
            .Concat(Enumerable.Range(0, 20).Select(_ => E("AttentionRequired", "Projects", false))) // never shown: not his fault
            .Concat(Enumerable.Range(0, 9).Select(_ => E("AttentionRequired", "Guardian", true)))   // self-checks always show
            .ToList();
        var quiet = AttentionNoise.QuietSources(events, Now);
        Assert.Equal(new[] { "Teams" }, quiet.ToArray());
        Assert.Empty(AttentionNoise.QuietSources(events, Now, keepLoud: ["Teams"]));
    }

    [Fact]
    public void Old_events_fall_out_of_the_window_and_releases_count_as_shown()
    {
        var events = Enumerable.Range(0, 9).Select(_ => E("AttentionRequired", "Email", true, daysAgo: 40))
            .Concat(Enumerable.Range(0, 8).Select(_ => E("InterruptionReleased", "Duties")))
            .ToList();
        Assert.Equal(new[] { "Duties" }, AttentionNoise.QuietSources(events, Now).ToArray());
    }

    [Fact]
    public void Breakdown_counts_by_source()
    {
        var stats = AttentionNoise.BySource(new[]
        {
            E("AttentionRequired", "Email", true), E("AttentionRequired", "Email", false), E("AttentionOpened", "Email"),
            E("AttentionResolved", "Email", outcome: "Dismissed"), E("AttentionRequired", "Teams")
        });
        var email = stats.Single(s => s.Source == "Email");
        Assert.Equal((2, 1, 1, 1), (email.Raised, email.Shown, email.Opened, email.Dismissed));
        Assert.Equal(0, stats.Single(s => s.Source == "Teams").Shown);
    }
}

public sealed class StopQuieteningParseTests
{
    [Theory]
    [InlineData("stop quietening Teams", "Teams")]
    [InlineData("bring back the Email chase items", "Email chase")]
    public void Parses(string text, string source)
    {
        var m = Nekomata.Core.Guardian.Commands.GuardianCommandParser.Parse(text);
        Assert.Equal(Nekomata.Core.Guardian.Commands.GuardianCommandIntent.StopQuietening, m.Intent);
        Assert.Equal(source, m.Argument);
    }

    [Fact]
    public void Self_check_failures_need_judgement() =>
        Assert.True(Nekomata.Core.Guardian.Authority.GuardianAttentionPolicy.Assess("Guardian", "Warning", "Worker · Teams alerts isn't working",
            "hasn't reported at all", "self_check").RequiresJudgement);
}
