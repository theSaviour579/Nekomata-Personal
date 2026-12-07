using Nekomata.Models.Guardian;
using Nekomata.Models.Projects;
using Nekomata.Models.Tasks;

namespace Nekomata.Core.Workspace;

/// <summary>What the projects and tasks window shows. Status: "All", "Not completed", or a task status.</summary>
public sealed record WorkBoardFilter(string Status = WorkBoard.NotCompleted, string Owner = WorkBoard.AnyOwner,
    long? ProjectId = null, string Search = "");

/// <summary>A dependency recorded against a task or project: an open loop (waiting on someone, a decision or approval
/// needed, a follow-up due). Read-only here.</summary>
public sealed record WorkDependency(string Kind, string Text, DateTimeOffset? FollowUpAt)
{
    public bool IsBlocker => Kind is "Decision" or "Approval" or "Information" or "Meeting" or "Waiting on me";
    public string Line => FollowUpAt is { } at ? $"{Kind}: {Text} · follow up {at.LocalDateTime:ddd d MMM}" : $"{Kind}: {Text}";
}

/// <param name="Gate">Whether the task can be worked on now, why not, and the next step (the planning gate's own verdict).</param>
public sealed record WorkBoardTask(NekomataTask Task, IReadOnlyList<WorkDependency> Dependencies, TaskActionabilityResult Gate)
{
    public DateTimeOffset? NextFollowUp => Dependencies.Where(d => d.FollowUpAt is not null).Min(d => d.FollowUpAt);
}

/// <summary>One project (or "No project") with its tasks after filtering.</summary>
public sealed record WorkBoardProject(NekomataProject? Project, IReadOnlyList<WorkBoardTask> Tasks,
    IReadOnlyList<WorkDependency> Dependencies, int OpenCount, int OnHoldCount, int CompletedCount, int ActionableCount = 0)
{
    public string Name => Project?.Name ?? "No project";
    public long ProjectKey => Project?.Id ?? 0;
}

/// <summary>
/// The projects and tasks view over the authoritative stores (assistant.projects, assistant.tasks and the open loops),
/// pure so it's tested. Every project is listed, including ones with no tasks and tasks Autopilot hasn't scheduled;
/// tasks without a project are grouped under "No project".
/// </summary>
public static class WorkBoard
{
    public const string AllStatuses = "All";
    public const string NotCompleted = "Not completed";
    public const string AnyOwner = "Anyone";
    public const string Me = "Me";
    public const string Open = "Open";
    public const string OnHold = "On Hold";
    public const string Completed = "Completed";

    /// <summary>The task statuses the store uses (Completed and Open are also what Complete and Reopen set).</summary>
    public const string Actionable = "Actionable";
    public const string NotActionable = "Not actionable";

    /// <summary>The states the user picks from (Ready … Completed); On Hold and Completed are stored in the status column.</summary>
    public static IReadOnlyList<string> TaskStatuses { get; } = WorkStates.All;
    public static IReadOnlyList<string> StatusFilters { get; } = [NotCompleted, Actionable, NotActionable, AllStatuses, .. WorkStates.All];
    public static IReadOnlyList<string> Priorities { get; } = ["Low", "Normal", "High", "Critical"];

    public static bool IsCompleted(NekomataTask task) => task.Status.Equals(Completed, StringComparison.OrdinalIgnoreCase);

    public static bool IsMine(NekomataTask task, string me) =>
        string.IsNullOrWhiteSpace(task.Owner) || task.Owner.Trim().Equals(me, StringComparison.OrdinalIgnoreCase);

    public static bool Matches(NekomataTask task, WorkBoardFilter filter, string me, DateTime? now = null)
    {
        var statusOk = filter.Status switch
        {
            AllStatuses => true,
            NotCompleted => !IsCompleted(task),
            Actionable => TaskActionability.Assess(task, now ?? DateTime.Now).Actionable,
            NotActionable => !IsCompleted(task) && !TaskActionability.Assess(task, now ?? DateTime.Now).Actionable,
            Open => task.Status.Equals(Open, StringComparison.OrdinalIgnoreCase),
            var s => TaskActionability.StateOf(task).Equals(s, StringComparison.OrdinalIgnoreCase)
        };
        if (!statusOk) return false;
        var ownerOk = filter.Owner switch
        {
            AnyOwner => true,
            Me => IsMine(task, me),
            "Others" => !IsMine(task, me),
            var o => (task.Owner ?? "").Trim().Equals(o, StringComparison.OrdinalIgnoreCase)
        };
        if (!ownerOk) return false;
        if (filter.ProjectId is { } project && (task.ProjectId ?? 0) != project) return false;
        if (filter.Search.Trim() is { Length: > 0 } search &&
            !(task.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
              (task.Description ?? "").Contains(search, StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    /// <summary>Owner choices: Anyone, Me, Others, then every named owner in the data.</summary>
    public static IReadOnlyList<string> Owners(IEnumerable<NekomataTask> tasks, string me) =>
        [AnyOwner, Me, "Others", .. tasks.Select(t => (t.Owner ?? "").Trim()).Where(o => o.Length > 0 && !o.Equals(me, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(o => o, StringComparer.OrdinalIgnoreCase)];

    public static WorkDependency Describe(GuardianOpenLoop loop)
    {
        var kind = loop.Type switch
        {
            OpenLoopType.AwaitingThem => "Waiting on",
            OpenLoopType.AwaitingMe => "Waiting on me",
            OpenLoopType.DecisionRequired => "Decision",
            OpenLoopType.ApprovalRequired => "Approval",
            OpenLoopType.InformationRequired => "Information",
            OpenLoopType.MeetingRequired => "Meeting",
            _ => "Follow up"
        };
        var text = loop.Type == OpenLoopType.AwaitingThem && loop.WaitingOn.Length > 0 ? $"{loop.WaitingOn} — {loop.Title}" : loop.Title;
        return new(kind, text, loop.DueAt);
    }

    public static IReadOnlyList<WorkBoardProject> Build(IEnumerable<NekomataTask> tasks, IEnumerable<NekomataProject> projects,
        IEnumerable<GuardianOpenLoop> loops, WorkBoardFilter filter, string me = "", DateTime? now = null)
    {
        var at = now ?? DateTime.Now;
        var openLoops = loops.Where(l => l.Status == OpenLoopStatus.Open).ToList();
        var byTask = openLoops.Where(l => l.TaskId is not null).GroupBy(l => l.TaskId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<WorkDependency>)g.Select(Describe).OrderBy(d => d.FollowUpAt ?? DateTimeOffset.MaxValue).ToList());
        var byProject = openLoops.Where(l => l.ProjectId is not null && l.TaskId is null).GroupBy(l => l.ProjectId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<WorkDependency>)g.Select(Describe).ToList());

        var all = tasks.ToList();
        var projectList = projects.ToList();
        var known = projectList.Select(p => p.Id).ToHashSet();
        var groups = new List<WorkBoardProject>();

        IEnumerable<NekomataProject?> keys = projectList
            .OrderBy(p => p.Status.Equals("Completed", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(p => p.DueAt ?? DateTime.MaxValue).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Cast<NekomataProject?>()
            .Append(null);
        foreach (var project in keys)
        {
            var key = project?.Id ?? 0;
            if (filter.ProjectId is { } wanted && wanted != key) continue;
            // A task whose project no longer exists shows under "No project" rather than vanishing.
            var own = all.Where(t => project is null ? t.ProjectId is null || !known.Contains(t.ProjectId.Value) : t.ProjectId == key).ToList();
            var shown = own.Where(t => Matches(t, filter with { ProjectId = null }, me, at))
                .OrderBy(t => IsCompleted(t) ? 1 : 0).ThenBy(t => t.DueAt ?? DateTime.MaxValue).ThenByDescending(t => t.PriorityScore).ThenBy(t => t.Id)
                .Select(t => new WorkBoardTask(t, byTask.GetValueOrDefault(t.Id, []), TaskActionability.Assess(t, at)))
                .ToList();
            if (project is null && own.Count == 0) continue;
            groups.Add(new(project, shown, project is null ? [] : byProject.GetValueOrDefault(key, []),
                own.Count(t => t.Status.Equals(Open, StringComparison.OrdinalIgnoreCase)),
                own.Count(t => t.Status.Equals(OnHold, StringComparison.OrdinalIgnoreCase)),
                own.Count(IsCompleted),
                own.Count(t => TaskActionability.Assess(t, at).Actionable)));
        }
        return groups;
    }
}
