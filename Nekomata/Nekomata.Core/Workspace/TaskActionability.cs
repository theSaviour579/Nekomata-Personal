using Nekomata.Models.Tasks;

namespace Nekomata.Core.Workspace;

/// <summary>The states a task can be in, as the user sees and edits them in the WORK window.</summary>
public static class WorkStates
{
    public const string Ready = "Ready";
    public const string InProgress = "In Progress";
    public const string WaitingOnColleague = "Waiting on Colleague";
    public const string WaitingOnSupplier = "Waiting on Supplier";
    public const string AwaitingDecision = "Awaiting Decision";
    public const string Blocked = "Blocked";
    public const string OnHold = "On Hold";
    public const string Future = "Future";
    public const string Completed = "Completed";

    public static IReadOnlyList<string> All { get; } =
        [Ready, InProgress, WaitingOnColleague, WaitingOnSupplier, AwaitingDecision, Blocked, OnHold, Future, Completed];

    /// <summary>The canonical spelling of a state; "Open" (the old status) and anything unknown are Ready.</summary>
    public static string Normalize(string? state) =>
        All.FirstOrDefault(s => s.Equals((state ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) ?? Ready;

    public static bool IsWaiting(string state) => state is WaitingOnColleague or WaitingOnSupplier or AwaitingDecision;
}

/// <summary>Whether a task can be worked on now, why not, and what the next step is.</summary>
public sealed record TaskActionabilityResult(string State, bool Actionable, string Reason, string NextStep, bool FollowUpDue,
    IReadOnlyList<TaskDependencyRef> OpenPrerequisites);

/// <summary>
/// The actionability gate. Planning only considers actionable tasks; everything else is explained. Nothing is assumed to be
/// resolved because time has passed: a waiting, blocked or dependent task stays out until the user (or the prerequisite's
/// completion) changes it. Only an explicit earliest-start date opens with time. A due follow-up becomes its own small step.
/// </summary>
public static class TaskActionability
{
    /// <summary>The state a task is in: Completed and On Hold come from the status every reader already uses.</summary>
    public static string StateOf(NekomataTask task)
    {
        if (task.Status.Equals(WorkStates.Completed, StringComparison.OrdinalIgnoreCase)) return WorkStates.Completed;
        if (task.Status.Equals(WorkStates.OnHold, StringComparison.OrdinalIgnoreCase)) return WorkStates.OnHold;
        var state = WorkStates.Normalize(task.WorkState);
        return state is WorkStates.OnHold or WorkStates.Completed ? WorkStates.Ready : state;
    }

    public static TaskActionabilityResult Assess(NekomataTask task, DateTime now)
    {
        var state = StateOf(task);
        var open = task.Dependencies.Where(d => !d.IsResolved).ToList();
        var followUpDue = state is not (WorkStates.Completed or WorkStates.OnHold) && task.FollowUpAt is { } f && f <= now;
        var who = string.IsNullOrWhiteSpace(task.WaitingOn) ? null : task.WaitingOn.Trim();
        var reason = string.IsNullOrWhiteSpace(task.BlockingReason) ? null : task.BlockingReason.Trim();
        var followUp = task.FollowUpAt is { } at ? $"follow up {(at <= now ? "now" : at.ToString("ddd d MMM"))}" : null;

        // Not actionable: a due follow-up is offered as its own step; the task itself stays out of the plan.
        TaskActionabilityResult No(string why, string next) => new(state, false, why, next, followUpDue, open);

        switch (state)
        {
            case WorkStates.Completed: return new(state, false, "Completed.", "", false, []);
            case WorkStates.OnHold:
                return new(state, false, "On hold" + (reason is null ? "." : $": {reason}."), "Resume it (set Ready) when it can go ahead.", false, open);
            case WorkStates.Blocked:
                return No("Blocked: " + (reason ?? "no reason recorded") + ".", followUp is not null ? $"Chase the blocker ({followUp}); set Ready once it's resolved." : "Resolve the blocker, then set Ready.");
            case WorkStates.WaitingOnColleague or WorkStates.WaitingOnSupplier:
                return No($"Waiting on {who ?? (state == WorkStates.WaitingOnSupplier ? "a supplier" : "a colleague")}" + (reason is null ? "." : $": {reason}."),
                    followUp is not null ? $"{Cap(followUp)} with {who ?? "them"}; set Ready when they come back." : $"Set a follow-up date, or Ready when {who ?? "they"} come back.");
            case WorkStates.AwaitingDecision:
                return No($"Awaiting a decision{(who is null ? "" : $" from {who}")}" + (reason is null ? "." : $": {reason}."),
                    followUp is not null ? $"{Cap(followUp)} on the decision; set Ready once it's made." : "Set Ready once the decision is made.");
        }

        if (open.Count > 0)
            return No("Waiting for " + string.Join(", ", open.Select(d => $"#{d.DependsOnTaskId} {d.Title}")) + " to be completed.",
                $"Complete #{open[0].DependsOnTaskId} {open[0].Title} first.");
        if (task.ActionableFrom is { } from && from.Date > now.Date)
            return No($"Not actionable until {from:ddd d MMM}.", $"Starts {from:ddd d MMM}.");
        if (state == WorkStates.Future && task.ActionableFrom is null)
            return No("Future: no start date set.", "Set an earliest start date, or Ready to start now.");
        return new(state, true, state == WorkStates.InProgress ? "In progress." : "Ready.", "Work on it.", false, []);
    }

    /// <summary>
    /// Checks a requested state against what it needs. Returns why it can't be set, or null. Blocked needs a reason,
    /// waiting needs who, Future needs a start date.
    /// </summary>
    public static string? ValidateTransition(string state, string? blockingReason, string? waitingOn, DateTime? actionableFrom) =>
        WorkStates.Normalize(state) switch
        {
            WorkStates.Blocked when string.IsNullOrWhiteSpace(blockingReason) => "Say what it's blocked by.",
            WorkStates.WaitingOnColleague or WorkStates.WaitingOnSupplier when string.IsNullOrWhiteSpace(waitingOn) => "Say who it's waiting on.",
            WorkStates.Future when actionableFrom is null => "Set the earliest start date for future work.",
            _ => null
        };

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

/// <summary>Task prerequisites as a graph; refuses any link that would make a task depend on itself, however indirectly.</summary>
public static class TaskDependencyGraph
{
    /// <summary>The chain that a new set of prerequisites for <paramref name="taskId"/> would close into a loop, or null.</summary>
    public static IReadOnlyList<long>? FindCycle(IEnumerable<(long TaskId, long DependsOnTaskId)> edges, long taskId, IEnumerable<long> dependsOn)
    {
        var graph = edges.Where(e => e.TaskId != taskId)
            .GroupBy(e => e.TaskId).ToDictionary(g => g.Key, g => g.Select(e => e.DependsOnTaskId).ToList());
        foreach (var start in dependsOn.Distinct())
        {
            if (start == taskId) return [taskId, taskId];
            // Can the prerequisite reach this task through existing links? Then the new link closes a loop.
            var path = Path(graph, start, taskId, []);
            if (path is not null) return [taskId, .. path];
        }
        return null;
    }

    private static List<long>? Path(Dictionary<long, List<long>> graph, long from, long target, HashSet<long> seen)
    {
        if (from == target) return [from];
        if (!seen.Add(from)) return null;
        foreach (var next in graph.GetValueOrDefault(from, []))
            if (Path(graph, next, target, seen) is { } rest) return [from, .. rest];
        return null;
    }
}
