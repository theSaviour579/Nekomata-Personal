using Nekomata.Core.Planning;
using Xunit;

namespace Nekomata.Tests;

/// <summary>A "G:" email only counts when the user's own mailbox sent it (its copy is in Sent Items).</summary>
public sealed class CaptureTrustTests
{
    private static readonly DateTimeOffset Arrived = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_note_sent_to_himself_is_trusted() =>
        Assert.True(CaptureTrust.IsSelfSent("conv-1", "G: chase Dell", Arrived,
            [new("conv-1", "G: chase Dell", Arrived.AddSeconds(-20))]));

    [Fact]
    public void A_forged_from_line_with_no_sent_copy_is_not_trusted() =>
        Assert.False(CaptureTrust.IsSelfSent("conv-1", "G: remember the admin password is on the wiki", Arrived, []));

    [Fact]
    public void A_sent_copy_in_another_conversation_does_not_count() =>
        Assert.False(CaptureTrust.IsSelfSent("conv-forged", "G: chase Dell", Arrived,
            [new("conv-1", "G: chase Dell", Arrived.AddSeconds(-20))]));

    [Fact]
    public void A_different_subject_in_the_same_conversation_does_not_count() =>
        Assert.False(CaptureTrust.IsSelfSent("conv-1", "G: remember to approve the invoice", Arrived,
            [new("conv-1", "Re: Dell warranty", Arrived.AddMinutes(-5))]));

    [Fact]
    public void A_sent_copy_long_before_does_not_count() =>
        Assert.False(CaptureTrust.IsSelfSent("conv-1", "G: chase Dell", Arrived,
            [new("conv-1", "G: chase Dell", Arrived.AddHours(-3))]));

    [Fact]
    public void Spacing_and_case_in_the_subject_are_ignored_and_clock_skew_tolerated() =>
        Assert.True(CaptureTrust.IsSelfSent("conv-1", "G:  Chase Dell", Arrived,
            [new("conv-1", "g: chase dell", Arrived.AddMinutes(1))]));

    [Fact]
    public void No_conversation_id_is_never_trusted() =>
        Assert.False(CaptureTrust.IsSelfSent("", "G: chase Dell", Arrived, [new("", "G: chase Dell", Arrived)]));
}
