using Nekomata.AI.Models.Actions;

namespace Nekomata.Core.Guardian.Changes;

public class GuardianProjectChangeValidator
    : IGuardianProjectChangeValidator
{
    private static readonly HashSet<string>
        SupportedProperties =
        [
            "Priority", "Status", "NextAction"
        ];

    /// <summary>The statuses a project can be put in from a conversation.</summary>
    public static readonly string[] Statuses = ["Active", "On Hold", "Completed", "Cancelled"];

    public bool CanApply(
        GuardianChange change)
    {
        ArgumentNullException.ThrowIfNull(change);

        if (!SupportedProperties.Contains(change.Property, StringComparer.OrdinalIgnoreCase)) return false;
        // Status must be one of the known values ("On Hold – awaiting the new server" goes in Reason/NextAction, not here).
        if (change.Property.Equals("Status", StringComparison.OrdinalIgnoreCase))
            return Statuses.Contains(change.NewValue?.Trim(), StringComparer.OrdinalIgnoreCase);
        return !string.IsNullOrWhiteSpace(change.NewValue);
    }
}