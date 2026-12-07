using Nekomata.Core.Guardian;
using Xunit;

namespace Nekomata.Tests;

public sealed class GuardianPersonalityTests
{
    // Always "rolls" an aside, so only the rules decide.
    private sealed class Always : Random
    {
        public override double NextDouble() => 0;
        public override int Next(int maxValue) => 0;
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private static string Aside(string decorated, string reply) => decorated[reply.Length..].Trim();

    [Fact]
    public void Professional_never_adds_humour()
    {
        var wit = new GuardianWit(new Always());
        for (var i = 0; i < 20; i++)
            Assert.Equal("Done. Task added.", wit.Decorate("Done. Task added.", PersonalityLevel.Professional, true, Start.AddHours(i)));
    }

    [Fact]
    public void An_aside_follows_the_reply_which_is_never_changed()
    {
        const string reply = "You have 9 tasks due today and two meetings back-to-back.";
        var decorated = new GuardianWit(new Always()).Decorate(reply, PersonalityLevel.Balanced, true, Start);
        Assert.StartsWith(reply + "\n\n", decorated);
        Assert.NotEmpty(Aside(decorated, reply));
    }

    [Theory]
    [InlineData("Incident declared: the VPN is down for everyone.")]
    [InlineData("Security alert: risky sign-in for Sam Lee.")]
    [InlineData("Simulation failure · Jane Smith: link clicked.")]
    [InlineData("Last night's backup failed on NAS01.")]
    [InlineData("Noted for Sam's disciplinary meeting on Monday.")]
    [InlineData("Jo is off sick today; her 1:1 is moved.")]
    [InlineData("Draft saved to Outlook: Dear John, thank you for your patience.")]
    [InlineData("Which task or project would you like scheduled for Friday, Sir?")]
    public void Serious_external_and_question_replies_get_no_humour(string reply)
    {
        var wit = new GuardianWit(new Always());
        Assert.Equal(reply, wit.Decorate(reply, PersonalityLevel.Playful, true, Start));
    }

    [Fact]
    public void Humour_is_occasional_and_never_repeats_until_the_set_is_used()
    {
        var wit = new GuardianWit(new Always());
        const string reply = "Scheduled for Friday at 10:00.";
        Assert.NotEqual(reply, wit.Decorate(reply, PersonalityLevel.Balanced, true, Start));
        Assert.Equal(reply, wit.Decorate(reply, PersonalityLevel.Balanced, true, Start.AddMinutes(20))); // too soon
        var asides = Enumerable.Range(1, 3).Select(i => Aside(wit.Decorate(reply, PersonalityLevel.Balanced, true, Start.AddHours(i)), reply)).ToList();
        Assert.Equal(3, asides.Distinct().Count());
    }

    [Fact]
    public void Without_the_formal_manner_the_aside_drops_Sir()
    {
        const string reply = "Delegated to Sam.";
        var decorated = new GuardianWit(new Always()).Decorate(reply, PersonalityLevel.Balanced, sir: false, Start);
        Assert.DoesNotContain("Sir", Aside(decorated, reply));
    }

    [Fact]
    public void The_AI_instruction_follows_the_level_and_keeps_the_boundaries()
    {
        var professional = GuardianPersonality.Instruction(PersonalityLevel.Professional);
        Assert.Contains("No humour, sarcasm or asides", professional);
        Assert.Contains("lead with the answer or recommendation", professional);   // concise at every level
        Assert.Contains("unmistakably JARVIS", GuardianPersonality.Instruction(PersonalityLevel.Playful));
        Assert.Contains("friendly teasing", GuardianPersonality.Instruction(PersonalityLevel.Playful));
        Assert.Contains("in the wording itself", GuardianPersonality.Instruction(PersonalityLevel.Balanced));
        foreach (var level in new[] { PersonalityLevel.Balanced, PersonalityLevel.Playful })
        {
            var instruction = GuardianPersonality.Instruction(level);
            Assert.Contains("Drop the personality entirely for incidents", instruction);
            Assert.Contains("Never put humour in emails", instruction);
            Assert.Contains("never changes what a command does", instruction);
            Assert.Contains("around 90 words", instruction);
            Assert.Contains("give a view, not a list of considerations", instruction);
            Assert.DoesNotContain("Shall I", instruction);                        // no stock lines to parrot
        }
        Assert.Equal(PersonalityLevel.Balanced, GuardianPersonality.Parse(null));
        Assert.Equal(PersonalityLevel.Balanced, GuardianPersonality.Parse("cheeky"));
        Assert.Equal(PersonalityLevel.Playful, GuardianPersonality.Parse("playful"));
    }

    // The live regression scenarios. What the AI says can't be asserted here; what is asserted is the part Guardian
    // controls: the local aside follows the topic, the cooldown and the serious-context rule.
    [Theory]
    [InlineData("You have 14 tasks due this week and 6 hours of meetings tomorrow.", true)]     // "What's my workload looking like?"
    [InlineData("Starting another project would put 3 projects behind; the team has room.", true)] // "I'm thinking of starting another project."
    [InlineData("Sam has room for two of these; delegate the licence review.", true)]            // "Should I delegate more work?"
    [InlineData("Security incident: suspicious sign-ins for two accounts; MFA reset started.", false)]
    public void Regression_scenarios_get_character_except_in_an_incident(string reply, bool asideAllowed)
    {
        var decorated = new GuardianWit(new Always()).Decorate(reply, PersonalityLevel.Playful, true, Start);
        Assert.StartsWith(reply, decorated);                                       // the facts are never changed
        Assert.Equal(asideAllowed, decorated.Length > reply.Length);
    }
}
