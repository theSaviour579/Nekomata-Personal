using Nekomata.Models.Tasks;
using Nekomata.Models.Workspace;

namespace Nekomata.Core.Planning;

public class DailyPlanner : IDailyPlanner
{
    public NekomataWorkspace BuildPlan(NekomataWorkspace workspace)
    {
        var current = DateTime.Today.AddHours(8);

        // Only work that can be done today gets a slot; the rest is explained by the actionability gate.
        var now = DateTime.Now;
        foreach (var task in workspace.Tasks
                     .Where(x => Nekomata.Core.Workspace.TaskActionability.Assess(x, now).Actionable)
                     .OrderByDescending(x => x.PriorityScore))
        {
            task.StartAt = current;
            task.FinishAt = current.AddMinutes(task.EstimatedMinutes);

            current = task.FinishAt ?? current;
        }

        return workspace;
    }
}