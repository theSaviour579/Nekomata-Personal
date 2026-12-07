using Nekomata.AI.Models.Actions;
using Nekomata.Core.Missions.Candidates;
using Nekomata.Core.Missions.Scoring;
using Nekomata.Models.Planning;
using Nekomata.Models.Workspace;

namespace Nekomata.Core.Planning;

/// <summary>Why something isn't in the weekly plan at all (gate, ownership).</summary>
public sealed record WeeklyExclusion(string Title, string Reason);

/// <summary>
/// Glue between the workspace and <see cref="WeeklyAllocationPlanner"/>: the working week, the work to place (the existing
/// ranking, after the actionability gate and ownership), and the reviewable proposal. No values are invented: scores and
/// reasons come from the existing ranking; tasks that open later in the week are scored by the same scorer.
/// </summary>
public static class WeeklyPlanning
{
    public const string ActionType = "weekly_plan";

    /// <summary>The rest of this working week (today included while there's time left), or next week from Friday evening.</summary>
    public static IReadOnlyList<WorkingWindow> WorkingWeek(DateTimeOffset now, WorkingDaySettings hours)
    {
        var local = now.LocalDateTime;
        var day = local.Date;
        if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || day.DayOfWeek == DayOfWeek.Friday && local.TimeOfDay >= hours.EndTime)
            do day = day.AddDays(1); while (day.DayOfWeek != DayOfWeek.Monday);
        else if (local.TimeOfDay >= hours.EndTime) day = day.AddDays(1);
        var windows = new List<WorkingWindow>();
        for (var d = day; windows.Count < 5 && d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday); d = d.AddDays(1))
            windows.Add(Window(d, hours));
        return windows;
    }

    public static WorkingWindow Window(DateTime date, WorkingDaySettings hours)
    {
        DateTimeOffset At(TimeSpan t) => new(date.Date + t, TimeZoneInfo.Local.GetUtcOffset(date.Date + t));
        return new(DateOnly.FromDateTime(date), At(hours.StartTime), At(hours.EndTime),
            hours.IncludeLunchBreak ? At(hours.LunchStartTime) : null,
            hours.IncludeLunchBreak ? TimeSpan.FromMinutes(hours.LunchDurationMinutes) : TimeSpan.Zero);
    }

    /// <summary>
    /// Work for the week, best first: ranked task candidates and due follow-ups (gate already applied), skipping work owned by
    /// someone else, then tasks whose earliest start falls later this week, scored the same way. Halo tickets and projects
    /// without tasks are left to the reactive reserve and the existing commands.
    /// </summary>
    public static (IReadOnlyList<WeeklyWorkItem> Work, IReadOnlyList<WeeklyExclusion> Excluded) WorkFrom(
        NekomataWorkspace workspace, IReadOnlyList<WorkingWindow> days, string me)
    {
        var tasks = workspace.Tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        var excluded = workspace.PlanningExclusions.Select(e => new WeeklyExclusion(e.Title, $"{e.Reason} Next: {e.NextStep}")).ToList();
        var work = new List<(WeeklyWorkItem Item, int Order)>();
        var order = 0;
        foreach (var c in workspace.RankedMissionCandidates)
        {
            var followUp = c.SourceType.Equals("FollowUp", StringComparison.OrdinalIgnoreCase);
            if (!followUp && !c.SourceType.Equals("Task", StringComparison.OrdinalIgnoreCase)) continue;
            if (!followUp && c.TaskId is long id && tasks.TryGetValue(id, out var task) &&
                !string.IsNullOrWhiteSpace(task.Owner) && !task.Owner.Trim().Equals(me, StringComparison.OrdinalIgnoreCase))
            {
                excluded.Add(new(c.Title, $"Owned by {task.Owner.Trim()}, so not in your plan."));
                continue;
            }
            var key = followUp ? c.SourceRecordId ?? c.Title : $"task:{c.TaskId}";
            if (work.Any(w => w.Item.Key == key)) continue;
            work.Add((new(key, followUp ? null : c.TaskId, c.ProjectId, c.Title, Math.Max(0, c.EstimatedMinutes), c.Score, c.DueAt, null,
                followUp, c.RecommendationReason), order++));
        }

        // Tasks that become actionable on a later day this week, through the same gate and scorer.
        var planned = work.Where(w => w.Item.TaskId is not null).Select(w => w.Item.TaskId!.Value).ToHashSet();
        var scorer = new MissionCandidateScorer();
        foreach (var day in days.Skip(1))
        {
            var opening = workspace.Tasks.Where(t => !planned.Contains(t.Id) && t.ActionableFrom?.Date == day.Day.ToDateTime(TimeOnly.MinValue) &&
                                                      (string.IsNullOrWhiteSpace(t.Owner) || t.Owner.Trim().Equals(me, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (opening.Count == 0) continue;
            var later = new TaskMissionCandidateProvider { Now = () => day.Start.LocalDateTime }
                .GetCandidates(new NekomataWorkspace { Tasks = opening }).Where(c => c.SourceType == "Task").ToList();
            foreach (var c in later)
            {
                scorer.Score(c);
                planned.Add(c.TaskId!.Value);
                work.Add((new($"task:{c.TaskId}", c.TaskId, c.ProjectId, c.Title, Math.Max(0, c.EstimatedMinutes), c.Score, c.DueAt, day.Day,
                    false, $"Can start {day.Day:ddd d MMM}. {c.RecommendationReason}"), order++));
            }
        }
        var ranked = work.OrderByDescending(w => w.Item.Score).ThenBy(w => w.Order).Select(w => w.Item).ToList();
        return (ranked, excluded);
    }

    /// <summary>The plan as a reviewable proposal: one CreateFocusBlock per block, applied atomically after approval.</summary>
    public static GuardianActionResponse ToProposal(WeeklyPlan plan, IReadOnlyList<WeeklyExclusion> excluded, int reactivePercent)
    {
        var planned = plan.Days.Sum(d => d.PlannedMinutes);
        var reserve = plan.Days.Sum(d => d.ReactiveMinutes);
        var spare = plan.Days.Sum(d => d.SpareMinutes);
        var lines = new List<string>();
        if (plan.Days.Count == 0) lines.Add("There are no working days left to plan.");
        else
        {
            var first = plan.Days.Min(d => d.Day);
            var last = plan.Days.Max(d => d.Day);
            lines.Add(plan.Blocks.Count == 0
                ? $"No new focus time fits {first:ddd d} to {last:ddd d MMM}; {Hours(reserve)} stays reserved for reactive IT work ({reactivePercent}%)."
                : $"Recommended plan, {first:ddd d} to {last:ddd d MMM}: {plan.Blocks.Count} focus blocks, {Hours(planned)} of work. " +
                  $"{Hours(reserve)} kept for reactive IT work ({reactivePercent}%), {Hours(spare)} spare.");
            lines.Add("By day: " + string.Join(" · ", plan.Days.Select(d => $"{d.Day:ddd} {Hours(d.PlannedMinutes)} planned, {Hours(d.MeetingMinutes)} meetings")));
        }
        if (plan.Priorities.Count > 0)
            lines.Add("Why this order:\n" + string.Join("\n", plan.Priorities.Select((p, i) => $"{i + 1}. {p}")));
        var notPlanned = plan.Unscheduled.Where(u => u.RemainingMinutes > 0).ToList();
        if (notPlanned.Count > 0)
            lines.Add("Not planned:\n" + string.Join("\n", notPlanned.Take(5).Select(u => $"- {u.Title}: {u.Reason}")) +
                      (notPlanned.Count > 5 ? $"\n- and {notPlanned.Count - 5} more." : ""));
        if (excluded.Count > 0)
            lines.Add("Waiting, blocked or someone else's:\n" + string.Join("\n", excluded.Take(5).Select(e => $"- {e.Title}: {e.Reason}")) +
                      (excluded.Count > 5 ? $"\n- and {excluded.Count - 5} more." : ""));
        lines.Add("Meetings are never moved. Nothing changes until you approve; if the calendar or priorities change first, the plan is rebuilt.");

        return new GuardianActionResponse
        {
            ActionType = ActionType,
            Confidence = 80,
            Message = string.Join("\n\n", lines),
            Changes = plan.Blocks.Select(b => new GuardianChange
            {
                Selected = true,
                EntityType = "Calendar",
                EntityId = b.TaskId ?? 0,
                Property = "CreateFocusBlock",
                OldValue = string.Empty,
                NewValue = $"{b.Start:O}|{b.End:O}|{b.Label}",
                Reason = b.Why,
                Confidence = 80
            }).ToList()
        };
    }

    private static string Hours(int minutes) => WeeklyAllocationPlanner.Hours(minutes);
}
