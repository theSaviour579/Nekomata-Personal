using Nekomata.Core.Guardian.Outcomes;
using Nekomata.Core.Missions;
using Nekomata.Core.Workspace;
using Nekomata.Models.Guardian;
using Nekomata.Models.Missions;
using Nekomata.Models.Tasks;

namespace Nekomata.Core.Planning;

/// <summary>An approved Guardian focus block, as the calendar holds it.</summary>
public sealed record FocusBlock(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, long? TaskId);

public enum FocusResponseKind { Blocked, Interrupted, Deferred }

/// <summary>The reminder for a block whose focus session hasn't started: what to say, and the alternative when the
/// block's own work can't be done now.</summary>
public sealed record FocusReminder(string Message, bool WorkIsActionable, MissionCandidate? Alternative);

public sealed record FocusResponseResult(bool Applied, string Message);

/// <summary>
/// Focus accountability over Autopilot's own sampling (is a focus session running for the block? nothing else is watched).
/// One reminder per block, ever: the reminder is recorded in the workday journal first, so a restart doesn't repeat it.
/// Blocked, interrupted and deferred are recorded with their reasons; blocked and deferred also change the task through
/// the normal task service. Nothing is completed because a block ended, and the calendar isn't changed here: moving a
/// block stays with Autopilot's own rules ("push it"), and new blocks with the weekly plan's approval.
/// </summary>
public sealed class FocusAccountabilityService(WorkdayJournalService journal, WorkItemService work)
{
    public const string MissedStart = "FocusStartMissed";
    public const string Blocked = "FocusBlockBlocked";
    public const string Interrupted = "FocusBlockInterrupted";
    public const string Deferred = "FocusBlockDeferred";
    private static readonly TimeSpan MinimumLeft = TimeSpan.FromMinutes(10);

    /// <summary>Not before the delay, not in a meeting or while away, not when he's already on it, not for the last
    /// few minutes of a block, and never twice.</summary>
    public static bool ShouldRemind(FocusBlock block, DateTimeOffset now, TimeSpan delay, bool focusing, bool inMeeting, bool away) =>
        !focusing && !inMeeting && !away && now >= block.Start + delay && block.End - now >= MinimumLeft;

    /// <summary>Records the missed start and returns the reminder, or null when it isn't due or was already given
    /// (including before a restart).</summary>
    public async Task<FocusReminder?> RemindIfDueAsync(FocusBlock block, NekomataTask? task, IReadOnlyList<MissionCandidate> ranked,
        DateTimeOffset now, TimeSpan delay, bool focusing, bool inMeeting, bool away, string? otherWork = null)
    {
        if (!ShouldRemind(block, now, delay, focusing, inMeeting, away)) return null;
        var reminder = Compose(block, task, ranked, now, otherWork);
        var first = await journal.RecordIfAbsentAsync(new WorkdayEvent
        {
            EventType = MissedStart, Category = "Focus", Title = $"{block.Title} not started",
            Narrative = $"{(int)(now - block.Start).TotalMinutes} minutes into the block with no focus session." +
                        (reminder.WorkIsActionable ? "" : $" The work isn't actionable: {(reminder.Alternative is null ? "no alternative fits" : $"suggested {reminder.Alternative.Title}")}."),
            ExternalId = block.Id, TaskId = block.TaskId, Outcome = "Reminded", Significance = 30,
            Recommendation = reminder.Alternative?.Title ?? ""
        });
        return first ? reminder : null;
    }

    /// <summary>The reminder text: friendly, no criticism. When the block's work is no longer actionable, why, and the best
    /// actionable alternative for the time left (the existing ranking; never the same task).</summary>
    public static FocusReminder Compose(FocusBlock block, NekomataTask? task, IReadOnlyList<MissionCandidate> ranked, DateTimeOffset now,
        string? otherWork = null)
    {
        var into = Math.Max(0, (int)(now - block.Start).TotalMinutes);
        var left = Math.Max(0, (int)(block.End - now).TotalMinutes);
        var gate = task is null ? null : TaskActionability.Assess(task, now.LocalDateTime);
        if (gate is { Actionable: false })
        {
            var alternative = BestAlternative(ranked, task!.Id, left);
            var reason = char.ToLowerInvariant(gate.Reason[0]) + gate.Reason[1..];
            return new($"The {block.Title} block has started, but that work can't go ahead: {reason} " +
                       (alternative is null
                           ? $"Nothing else fits the {left} minutes left, so keep it for reactive work or say push it."
                           : $"The best use of the {left} minutes left is {alternative.Title}: say start {alternative.Title}, or push it."),
                false, alternative);
        }
        var instead = string.IsNullOrWhiteSpace(otherWork) ? "" : $" You're on {otherWork} at the moment.";
        return new($"The {block.Title} block started {into} minutes ago.{instead} Say start it, or push it to later; " +
                   "or tell me it's blocked, you were interrupted, or you're deferring it, and why.", true, null);
    }

    /// <summary>Records a response to the reminder. Blocked marks the task Blocked with the reason; deferred needs a reason
    /// and, with a date, sets the task's earliest start. Remaining effort is untouched in every case.</summary>
    public async Task<FocusResponseResult> RespondAsync(FocusResponseKind kind, FocusBlock block, NekomataTask? task, string? reason,
        DateOnly? until, IReadOnlyList<MissionCandidate> ranked, DateTimeOffset now)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim().TrimEnd('.');
        if (kind == FocusResponseKind.Blocked && reason is null) return new(false, $"What's {block.Title} blocked by?");
        if (kind == FocusResponseKind.Deferred && reason is null) return new(false, $"Why are you deferring {block.Title}?");
        reason ??= "urgent work";

        var remaining = task is null ? "" : $" Its remaining effort ({WeeklyAllocationPlanner.Hours(Math.Max(0, (task.PredictedCalendarMinutes > 0 ? task.PredictedCalendarMinutes : task.EstimatedMinutes) - task.ActualMinutes))}) is kept.";
        string message;
        switch (kind)
        {
            case FocusResponseKind.Blocked when task is not null:
                await work.UpdateAsync(task.Id, new WorkTaskEdit(WorkStates.Blocked, task.Priority, task.DueAt, task.Owner ?? "",
                    new WorkActionabilityEdit(reason, task.WaitingOn, task.FollowUpAt, task.ActionableFrom)));
                message = $"Noted: {task.Title} is blocked by {reason}. It's out of planning until you set it Ready.{remaining}";
                break;
            case FocusResponseKind.Blocked:
                message = $"Noted: {block.Title} is blocked by {reason}.";
                break;
            case FocusResponseKind.Deferred when task is not null && until is { } day:
                await work.UpdateAsync(task.Id, new WorkTaskEdit("Open", task.Priority, task.DueAt, task.Owner ?? "",
                    new WorkActionabilityEdit(task.BlockingReason, task.WaitingOn, task.FollowUpAt, day.ToDateTime(TimeOnly.MinValue))));
                message = $"Deferred {task.Title} to {day:ddd d MMM}: {reason}.{remaining} The weekly plan picks it up from then.";
                break;
            case FocusResponseKind.Deferred:
                message = $"Deferred {block.Title}: {reason}.{remaining} It stays open; say plan my week to place it again.";
                break;
            default:
                message = $"Noted: interrupted by {reason}.{remaining} Say push it to move the block later, or start it when you're back.";
                break;
        }

        await journal.RecordAsync(new WorkdayEvent
        {
            EventType = kind switch { FocusResponseKind.Blocked => Blocked, FocusResponseKind.Deferred => Deferred, _ => Interrupted },
            Category = "Focus", Title = $"{block.Title}: {kind.ToString().ToLowerInvariant()}", Narrative = reason,
            ExternalId = block.Id, TaskId = block.TaskId, UserDecision = kind.ToString(), Outcome = until is { } u ? $"Until {u:yyyy-MM-dd}" : "Recorded",
            Significance = 35
        });

        if (kind == FocusResponseKind.Blocked && task is not null)
        {
            var alternative = BestAlternative(ranked, task.Id, Math.Max(0, (int)(block.End - now).TotalMinutes));
            if (alternative is not null) message += $" For the rest of this block: {alternative.Title} (say start {alternative.Title}).";
        }
        return new(true, message);
    }

    /// <summary>The highest-ranked actionable work that fits the time, else the highest-ranked task to make progress on.</summary>
    public static MissionCandidate? BestAlternative(IReadOnlyList<MissionCandidate> ranked, long excludeTaskId, int minutes)
    {
        var others = ranked.Where(c => c.TaskId != excludeTaskId && c.IsActionable && !c.IsOnHold).ToList();
        return FreeWindowMissionPolicy.Select(others, minutes) ??
               others.Where(c => c.SourceType == "Task" && minutes >= 25).OrderBy(c => c.Rank <= 0 ? int.MaxValue : c.Rank).ThenByDescending(c => c.Score).FirstOrDefault();
    }
}

/// <summary>"It's blocked by the firewall change", "I was interrupted by a P1", "defer it till Monday because the
/// supplier is late". Start and push already have their own commands.</summary>
public sealed record FocusResponse(FocusResponseKind Kind, string Reason, string DayPhrase);

public static partial class FocusResponseParser
{
    public static FocusResponse? Parse(string? input)
    {
        var text = (input ?? "").Trim().TrimEnd('.', '!').Replace('’', '\'');
        if (BlockedRegex().Match(text) is { Success: true } b) return new(FocusResponseKind.Blocked, b.Groups["r"].Value.Trim(), "");
        if (InterruptedRegex().Match(text) is { Success: true } i) return new(FocusResponseKind.Interrupted, i.Groups["r"].Value.Trim(), "");
        if (DeferRegex().Match(text) is { Success: true } d) return new(FocusResponseKind.Deferred, d.Groups["r"].Value.Trim(), d.Groups["d"].Value.Trim());
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:(?:it'?s|it is|this is|that'?s|i'?m|i am)\s+)?blocked(?:\s+on\s+(?:it|this|that))?(?:(?:\s*[:,\-]\s*|\s+(?:by|because|as|on|waiting\s+(?:on|for))\s+)(?<r>.+))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex BlockedRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:(?:i\s+was|i'?ve\s+been|i\s+got|got|i'?m\s+being)\s+)?(?:interrupted|pulled\s+away|dragged\s+away|pulled\s+onto\s+something\s+urgent)(?:\s+by\s+urgent\s+work)?(?:(?:\s*[:,\-]\s*|\s+(?:by|with|for)\s+)(?<r>.+))?$|^(?:something\s+urgent|urgent\s+work)\s+came\s+up(?:\s*[:,\-]\s*(?<r>.+))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex InterruptedRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"^defer\s+(?:it|this|that|the\s+block|this\s+block|my\s+block)(?:\s+(?:until|till|to|for)\s+(?<d>.+?))?(?:(?:\s*[:,\-]\s*|\s+(?:because|as|since)\s+)(?<r>.+))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DeferRegex();
}
