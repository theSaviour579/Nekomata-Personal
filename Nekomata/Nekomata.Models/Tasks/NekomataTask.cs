namespace Nekomata.Models.Tasks;

using Nekomata.Models.Guardian;
public class NekomataTask
{
    public long Id { get; set; }

    public string Title { get; set; } = "";
    public string? Description { get; set; }

    public string Source { get; set; } = "Manual";
    public string Status { get; set; } = "Open";
    public string Priority { get; set; } = "Normal";

    public string Owner { get; set; } = "";
    public string? SuggestedDelegate { get; set; }

    public bool BusinessCritical { get; set; }
    public bool AccuracySensitive { get; set; }

    public int EstimatedMinutes { get; set; } = 30;
    public int OriginalEstimatedMinutes { get; set; }
    public int EstimateConfidencePercent { get; set; }
    public string EstimateLearningExplanation { get; set; } = "";
    public int PredictedActiveMinutes { get; set; }
    public int ExpectedInterruptionOverheadMinutes { get; set; }
    public int PredictedCalendarMinutes { get; set; }
    public DateTime? DueAt { get; set; }

    public int PriorityScore { get; set; }
    public DateTime? StartAt { get; set; }

    public DateTime? FinishAt { get; set; }

    public bool CanDelegate { get; set; }

    public bool IsScheduled { get; set; }

    /// <summary>Why the task can't proceed (stored from schema v39; was in memory only before).</summary>
    public string? BlockingReason { get; set; }

    /// <summary>
    /// Actionability within an open task: Ready, In Progress, Waiting on Colleague, Waiting on Supplier,
    /// Awaiting Decision, Blocked or Future. On Hold and Completed stay in <see cref="Status"/>, which keeps its
    /// existing meaning (Open, On Hold, Completed) for every other reader.
    /// </summary>
    public string WorkState { get; set; } = "Ready";

    /// <summary>The person or organisation the task is waiting on.</summary>
    public string? WaitingOn { get; set; }

    /// <summary>When to chase: a due follow-up is its own small step; the task itself stays where it is.</summary>
    public DateTime? FollowUpAt { get; set; }

    /// <summary>Not to be started before this date.</summary>
    public DateTime? ActionableFrom { get; set; }

    /// <summary>Existing tasks this one depends on, with their current status (assistant.task_dependencies).</summary>
    public List<TaskDependencyRef> Dependencies { get; set; } = [];

    public int ActualMinutes { get; set; }

    public bool Completed { get; set; }

    public DateTime? CompletedAt { get; set; }

    public int ContextSwitchCost { get; set; }

    public string Context { get; set; } = "General";

    // ---------- Guardian Intelligence ----------

    public decimal EstimatedBusinessValue { get; set; }

    public int RevenueImpact { get; set; }          // 0-5

    public int CustomerImpact { get; set; }         // 0-5

    public int ExecutiveVisibility { get; set; }    // 0-5

    public int AutomationPotential { get; set; }    // 0-5

    public bool RequiresSql { get; set; }

    public bool RequiresOutlook { get; set; }

    public bool RequiresFocus { get; set; }

    public bool Interruptible { get; set; }

    public bool Recurring { get; set; }

    public string Category { get; set; } = "";

    public string Tags { get; set; } = "";

    public MissionScoreBreakdown ScoreBreakdown { get; set; } = new();

    public long? ProjectId { get; set; }

    public bool IsCompleted =>
        string.Equals(
            Status,
            "Completed",
            StringComparison.OrdinalIgnoreCase);
}

/// <summary>A prerequisite task: this task can't start until it is completed.</summary>
public sealed class TaskDependencyRef
{
    public long TaskId { get; set; }
    public long DependsOnTaskId { get; set; }
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public bool IsResolved => string.Equals(Status, "Completed", StringComparison.OrdinalIgnoreCase);
}
