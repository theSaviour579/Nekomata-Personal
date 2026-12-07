using Nekomata.Core.Guardian.Autopilot;
using Nekomata.Core.Guardian.Commands;
using Xunit;

namespace Nekomata.Tests;

public sealed class LocationBlocksTests
{
    [Theory]
    [InlineData("Travel to warehouse and discuss barcode scanning before lunch", true)]
    [InlineData("Drive back to the office", true)]
    [InlineData("At the warehouse", true)]
    [InlineData("Guardian · Travel to warehouse", true)]
    [InlineData("Site visit - Bolton", true)]
    [InlineData("On-site with the supplier", true)]
    [InlineData("Look at the renewal pack", false)]
    [InlineData("Review travel expenses", false)]
    [InlineData("Plan the warehouse scanner rollout", false)]
    public void Recognises_location_blocks(string title, bool expected) => Assert.Equal(expected, LocationBlocks.IsLocation(title));

    [Fact]
    public void Parses_at_until()
    {
        var now = new DateTime(2026, 10, 29, 11, 40, 0);
        var at = LocationBlocks.ParseAt("I'm at the warehouse till 2", now);
        Assert.Equal(("At the warehouse", new DateTime(2026, 10, 29, 14, 0, 0)), at!.Value);
        Assert.Equal(new DateTime(2026, 10, 29, 15, 30, 0), LocationBlocks.ParseAt("at the warehouse until 3:30pm", now)!.Value.Until);
        Assert.Equal(new DateTime(2026, 10, 29, 13, 40, 0), LocationBlocks.ParseAt("on site at Bolton for 2 hours", now)!.Value.Until);
        Assert.Equal("At Bolton", LocationBlocks.ParseAt("on site at Bolton for 2 hours", now)!.Value.Title);
    }

    [Theory]
    [InlineData("I'm in a meeting till 3")]
    [InlineData("at the warehouse")]
    [InlineData("at the warehouse till 9am")]
    public void Ignores_non_locations_and_past_times(string text) =>
        Assert.Null(LocationBlocks.ParseAt(text, new DateTime(2026, 10, 29, 11, 40, 0)));

    [Fact]
    public void Parser_routes_it() =>
        Assert.Equal(GuardianCommandIntent.AtLocation, GuardianCommandParser.Parse("I'm at the warehouse till 2").Intent);
}
