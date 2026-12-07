using Nekomata.Core.Guardian.Detective;
using Xunit;

namespace Nekomata.Tests;

public sealed class FrustrationAlertTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static EscalationRadar.Message M(string who, double hoursAgo, string subject, string text) =>
        new(who, who.Replace(' ', '.').ToLowerInvariant() + "@example.test", Now.AddHours(-hoursAgo), subject, text, "email");

    private static IReadOnlyList<EscalationRadar.Flag> Flags() => EscalationRadar.Assess(
    [
        M("Rebecca Smith", 50, "Sales report not loading", "Hi, the daily sales report isn't loading the latest figures."),
        M("Rebecca Smith", 26, "RE: Sales report not loading", "Any update on this?"),
        M("Rebecca Smith", 3, "RE: Sales report not loading", "Still waiting. This is getting ridiculous, we can't do our job without it."),
        M("Mark Hill", 30, "Printer on floor 2", "The printer still isn't working."),
        M("Mark Hill", 20, "RE: Printer on floor 2", "Any update on this? Still waiting."),
        M("Mark Hill", 2, "RE: Printer on floor 2", "If this isn't fixed today I will escalate this to my director."),
    ], Now);

    [Fact]
    public void Routine_frustration_is_not_raised_unasked_by_default()
    {
        var proactive = EscalationRadar.Proactive(Flags(), frustrationAlerts: false);
        var flag = Assert.Single(proactive);
        Assert.Equal("Mark Hill", flag.Person);
        Assert.True(flag.Escalating);
        Assert.Equal("Mark Hill is talking about escalating", flag.Title);
    }

    [Fact]
    public void Switching_frustration_alerts_on_raises_every_flag()
    {
        var flags = Flags();
        Assert.Equal(2, flags.Count);
        Assert.Equal(2, EscalationRadar.Proactive(flags, frustrationAlerts: true).Count);
        Assert.Contains(flags, f => f.Person == "Rebecca Smith" && !f.Escalating);
    }

    [Fact]
    public void Evidence_kept_for_unraised_flags_names_the_signals_but_never_the_words()
    {
        var rebecca = Assert.Single(Flags(), f => f.Person == "Rebecca Smith");
        var kinds = EscalationRadar.EvidenceKinds(rebecca);
        Assert.Contains("frustrated-tone", kinds);
        Assert.Contains("repeated-thread", kinds);
        Assert.DoesNotContain(kinds, k => k.Contains("ridiculous", StringComparison.OrdinalIgnoreCase) || k.Contains(' '));
    }
}
