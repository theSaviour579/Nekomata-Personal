using Nekomata.Models.Missions;
using Nekomata.Models.Workspace;

namespace Nekomata.Core.Missions.Candidates;

public class TaskMissionCandidateProvider
    : IMissionCandidateProvider
{
    public IEnumerable<MissionCandidate> GetCandidates(
        NekomataWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        // The actionability gate, before any scoring: only Ready, In Progress and started Future tasks with every
        // prerequisite completed go on to prioritisation. The rest are explained; a due follow-up on one of them becomes
        // its own small step, without the task itself.
        var now = Now();
        var gated = workspace.Tasks
            .Where(task =>
                string.Equals(task.Status, "Open", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(task.Status, "On Hold", StringComparison.OrdinalIgnoreCase))
            // A stored simulation-failure record is awareness, not work: kept as history, left out of planning.
            .Select(task => (Task: task, Gate: Nekomata.Core.Workspace.TaskActionability.Assess(task, now)))
            .ToList();
        workspace.PlanningExclusions = gated.Where(x => !x.Gate.Actionable)
            .Select(x => new PlanningExclusion(x.Task.Id, x.Task.Title, x.Gate.State, x.Gate.Reason, x.Gate.NextStep, x.Gate.FollowUpDue))
            .ToList();
        // One follow-up step per task, however often the plan is rebuilt.
        var followUps = gated.Where(x => !x.Gate.Actionable && x.Gate.FollowUpDue).DistinctBy(x => x.Task.Id)
            .Select(x => FollowUpStep(x.Task, x.Gate)).ToList();

        return gated.Where(x => x.Gate.Actionable).Select(x => x.Task)
            .Select(task => new MissionCandidate
            {
                SourceType = "Task",
                IsOnHold = string.Equals(task.Status, "On Hold", StringComparison.OrdinalIgnoreCase),

                TaskId = task.Id,
                ProjectId = task.ProjectId,

                Title = task.Title,
                Description = task.Description ?? "",

                Priority = task.Priority,
                // PriorityScore is already composite. Mission scoring adds its
                // explicit priority/value factors, so using it here double-counts.
                BaseScore = 0,
                Score = 0,

                BusinessValue =
                    task.EstimatedBusinessValue,

                EstimatedMinutes =
                    Math.Max((task.PredictedCalendarMinutes > 0 ? task.PredictedCalendarMinutes : task.EstimatedMinutes) - task.ActualMinutes, 1),
                EnteredEstimateMinutes = task.OriginalEstimatedMinutes > 0 ? task.OriginalEstimatedMinutes : task.EstimatedMinutes,
                PredictedActiveMinutes = task.PredictedActiveMinutes > 0 ? task.PredictedActiveMinutes : task.EstimatedMinutes,
                InterruptionOverheadMinutes = task.ExpectedInterruptionOverheadMinutes,
                PredictionExplanation = task.EstimateLearningExplanation,

                DueAt = task.DueAt,

                Progress = task.EstimatedMinutes <= 0
                    ? 0
                    : Math.Clamp(
                        task.ActualMinutes / (double)task.EstimatedMinutes,
                        0,
                        1),

                AtRisk =
                    task.DueAt is not null &&
                    task.DueAt.Value < DateTime.Now,

                RecommendationReason =
                    BuildReason(task),
                Strengths =
    task.ScoreBreakdown?.Positives?.ToList() ?? [],

                Risks =
    task.ScoreBreakdown?.Negatives?.ToList() ?? [],

                GuardianDecision =
    task.ScoreBreakdown?.Recommendation
    ?? $"Complete {task.Title} before lower-priority work.",
            })
            .Concat(followUps)
            .ToList();
    }

    /// <summary>Clock for the gate; tests set it.</summary>
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;

    /// <summary>A due follow-up as a separate, short step. It has no task id, so planning it never schedules (or
    /// completes) the waiting or blocked task itself.</summary>
    private static MissionCandidate FollowUpStep(Nekomata.Models.Tasks.NekomataTask task, Nekomata.Core.Workspace.TaskActionabilityResult gate)
    {
        var who = string.IsNullOrWhiteSpace(task.WaitingOn) ? null : task.WaitingOn.Trim();
        return new MissionCandidate
        {
            SourceType = "FollowUp",
            SourceRecordId = Nekomata.Core.Workspace.TaskFollowUps.Key(task.Id),
            TaskId = null,
            ProjectId = task.ProjectId,
            Title = who is null ? $"Follow up: {task.Title}" : $"Follow up with {who}: {task.Title}",
            Description = $"{gate.Reason} Only the follow-up is planned; '{task.Title}' stays out of the plan until it is set Ready.",
            Priority = task.Priority,
            EstimatedMinutes = 10,
            EnteredEstimateMinutes = 10,
            PredictedActiveMinutes = 10,
            DueAt = task.FollowUpAt,
            RecommendationReason =
                $"Follow-up due {task.FollowUpAt:ddd d MMM}. {gate.Reason} Only the follow-up is planned; " +
                $"'{task.Title}' stays out of the plan until it is set Ready.",
            GuardianDecision = $"Chase {(who ?? "the blocker")} on '{task.Title}'.",
        };
    }

    private static string BuildReason(
        Nekomata.Models.Tasks.NekomataTask task)
    {
        var reasons = new List<string>();

        if (task.BusinessCritical)
            reasons.Add("business critical");

        if (task.DueAt is not null)
        {
            var days =
                (task.DueAt.Value.Date - DateTime.Today).Days;

            if (days < 0)
                reasons.Add("overdue");
            else if (days == 0)
                reasons.Add("due today");
            else if (days <= 3)
                reasons.Add($"due in {days} days");
        }

        if (task.EstimatedBusinessValue > 0)
        {
            reasons.Add(
                $"estimated value " +
                $"{task.EstimatedBusinessValue:C0}");
        }

        if (task.RequiresFocus)
            reasons.Add("requires focused work");

        if (!string.IsNullOrWhiteSpace(task.EstimateLearningExplanation))
            reasons.Add(task.EstimateLearningExplanation);

        return reasons.Count == 0
            ? "Highest current task priority."
            : string.Join(", ", reasons);
    }
}
