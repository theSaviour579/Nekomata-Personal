using Nekomata.Core.Guardian.Anticipation;
using Xunit;

namespace Nekomata.Tests;

public sealed class MeetingAttendeeTests
{
    [Theory]
    [InlineData("Brandon Van Heerden <brandon.vanheerden@trycare.co.uk>", "Brandon Van Heerden", "brandon.vanheerden@trycare.co.uk", "trycare.co.uk")]
    [InlineData("\"Wells, Sam\" <sam.wells@onecom.co.uk>", "Wells, Sam", "sam.wells@onecom.co.uk", "onecom.co.uk")]
    [InlineData("alex@supplier.com", "", "alex@supplier.com", "supplier.com")]
    [InlineData("Alex Jenkins", "Alex Jenkins", "", "")]
    public void Parses_the_calendar_formats(string value, string name, string address, string domain)
    {
        var a = MeetingAttendee.Parse(value);
        Assert.Equal((name, address, domain), (a.Name, a.Address, a.Domain));
    }

    [Fact]
    public void A_colleague_is_internal_and_the_domain_has_no_trailing_bracket()
    {
        var a = MeetingAttendee.Parse("Brandon Van Heerden <brandon.vanheerden@trycare.co.uk>");
        Assert.True(a.IsInternalTo("david.myers@trycare.co.uk"));
        Assert.False(a.IsInternalTo("someone@other.com"));
        Assert.True(MeetingAttendee.Parse("David Myers <David.Myers@trycare.co.uk>").IsSameAs("david.myers@trycare.co.uk"));
    }
}
