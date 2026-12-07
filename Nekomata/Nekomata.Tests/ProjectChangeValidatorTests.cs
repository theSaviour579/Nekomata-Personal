using Nekomata.AI.Models.Actions;
using Nekomata.Core.Guardian.Changes;
using Xunit;

namespace Nekomata.Tests;

public sealed class ProjectChangeValidatorTests
{
    private static GuardianChange C(string property, string value) => new() { EntityType = "Project", EntityId = 1, Property = property, NewValue = value };

    [Theory]
    [InlineData("Status", "On Hold", true)]
    [InlineData("Status", "on hold", true)]
    [InlineData("Status", "On Hold – awaiting new server", false)]
    [InlineData("NextAction", "Reopen once the new server is live and patched", true)]
    [InlineData("NextAction", "", false)]
    [InlineData("Priority", "High", true)]
    [InlineData("Name", "Something", false)]
    public void Accepts_status_next_action_and_priority(string property, string value, bool ok) =>
        Assert.Equal(ok, new GuardianProjectChangeValidator().CanApply(C(property, value)));
}
