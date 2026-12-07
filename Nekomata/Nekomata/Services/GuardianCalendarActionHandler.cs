using System.Globalization;
using Nekomata.AI.Models.Actions;
using Nekomata.Core.Guardian.Actions;
using Nekomata.Integrations.MicrosoftGraph.Calendar;
using Nekomata.Integrations.MicrosoftGraph.Models;
using System.Text.Json;

namespace Nekomata.UI.Services;

public sealed class GuardianCalendarActionHandler : IGuardianCalendarActionHandler
{
    private static readonly TimeSpan MinimumCreatedBlock = TimeSpan.FromMinutes(10);
    private readonly ICalendarService _calendar;
    private readonly CalendarUndoService _undo;

    public GuardianCalendarActionHandler(ICalendarService calendar, CalendarUndoService undo)
    {
        _calendar = calendar;
        _undo = undo;
    }

    public async Task ApplyAsync(GuardianActionResponse response, GuardianApplyResult result)
    {
        var changes = response.Changes
            .Where(change => change.Selected &&
                change.EntityType.Equals("Calendar", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // A whole plan (a decision simulation or the weekly plan) goes in completely or not at all.
        var atomicPlan = response.ActionType.Equals("decision_simulation_plan", StringComparison.OrdinalIgnoreCase) ||
                         response.ActionType.Equals("weekly_plan", StringComparison.OrdinalIgnoreCase);
        if (atomicPlan)
        {
            try
            {
                await ValidateAtomicPlanAsync(changes, cancellationToken: default);
            }
            catch (Exception ex)
            {
                result.Messages.Add($"⚠ The simulated plan was not applied because the calendar changed or contains a conflict: {ex.Message} Re-run the comparison to use the latest calendar.");
                return;
            }
        }

        if (changes.Count > 0) _undo.BeginBatch();

        foreach (var change in changes)
        {
            try
            {
                var operation = new string(change.Property.Where(char.IsLetterOrDigit).ToArray())
                    .ToLowerInvariant();
                switch (operation)
                {
                    case "createfocusblock":
                    case "createcalendarblock":
                    case "schedulefocusblock":
                        await CreateAsync(change, result);
                        break;
                    case "movenekomatablock":
                    case "movefocusblock":
                        await MoveAsync(change, result);
                        break;
                    default:
                        throw new InvalidOperationException($"Unsupported operation '{change.Property}'.");
                }
            }
            catch (Exception ex)
            {
                result.Messages.Add($"⚠ Skipped {Describe(change)}: {ex.Message}");
                if (atomicPlan)
                {
                    var fullyRolledBack = await RollBackAtomicPlanAsync(result, changes);
                    _undo.CancelBatch();
                    result.Messages.Add(fullyRolledBack
                        ? "↩ The blocks created by this attempt were removed; no partial simulated plan was left in the calendar."
                        : "⚠ Some blocks could not be removed automatically. Review the calendar entries named in the rollback warning.");
                    return;
                }
            }
        }

        if (changes.Count > 0) _undo.CommitBatch();

        if (changes.Count > 0 && result.Actions.All(action => action.Type != "Calendar"))
            result.Success = false;
    }

    private async Task ValidateAtomicPlanAsync(IReadOnlyList<GuardianChange> changes, CancellationToken cancellationToken)
    {
        if (changes.Count == 0) throw new InvalidOperationException("The plan contains no selected calendar blocks.");
        var proposed = changes.Select(change =>
        {
            var operation = new string(change.Property.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (operation is not ("createfocusblock" or "createcalendarblock" or "schedulefocusblock"))
                throw new InvalidOperationException($"Unsupported simulated-plan operation '{change.Property}'.");
            var parts = Parse(change.NewValue, 3);
            var start = ParseDate(parts[0]);
            var end = ParseDate(parts[1]);
            ValidateRange(start, end);
            return (Change: change, Start: start, End: end, Title: parts[2]);
        }).OrderBy(x => x.Start).ToList();

        for (var index = 1; index < proposed.Count; index++)
        {
            if (proposed[index].Start < proposed[index - 1].End)
                throw new InvalidOperationException($"'{proposed[index - 1].Title}' overlaps '{proposed[index].Title}'.");
        }

        var rangeStart = proposed.Min(x => x.Start);
        var rangeEnd = proposed.Max(x => x.End);
        var offset = TimeZoneInfo.Local.GetUtcOffset(rangeStart.Date);
        var events = await _calendar.GetEventsAsync(
            new DateTimeOffset(rangeStart.Date, offset),
            new DateTimeOffset(rangeEnd.Date.AddDays(1), TimeZoneInfo.Local.GetUtcOffset(rangeEnd.Date)),
            cancellationToken);
        foreach (var block in proposed)
        {
            var conflict = events.FirstOrDefault(item => item.Start < block.End && item.End > block.Start);
            if (conflict is not null)
                throw new InvalidOperationException($"'{block.Title}' overlaps '{conflict.Subject}' at {block.Start:ddd HH:mm}.");
        }
    }

    private async Task<bool> RollBackAtomicPlanAsync(GuardianApplyResult result, IReadOnlyList<GuardianChange> changes)
    {
        var created = result.Actions
            .Where(action => action.Type == "Calendar" && action.Operation == "Create" && !string.IsNullOrWhiteSpace(action.ExternalId))
            .ToList();
        var rollbackFailures = new List<string>();
        foreach (var action in created.AsEnumerable().Reverse())
        {
            try { await _calendar.DeleteFocusEventAsync(action.ExternalId!); }
            catch (Exception ex) { rollbackFailures.Add($"{action.Title}: {ex.Message}"); }
        }
        result.Actions.RemoveAll(action => created.Contains(action));

        // A create that failed after Microsoft 365 had already made the event (a timeout or an unreadable response) leaves
        // a block nobody tracked. The plan was checked conflict-free before booking, so a Guardian-managed event with a
        // plan block's exact title and start can only have come from this attempt: remove it too. If the calendar can't be
        // read, say which slots to check rather than claim a clean rollback.
        var tracked = created.Select(action => action.ExternalId!).ToHashSet(StringComparer.Ordinal);
        var slots = changes.Select(change =>
        {
            try { var parts = Parse(change.NewValue, 3); return (Ok: true, Start: ParseDate(parts[0]), Title: parts[2].Trim()); }
            catch { return (Ok: false, Start: DateTimeOffset.MinValue, Title: ""); }
        }).Where(slot => slot.Ok).ToList();
        if (slots.Count > 0)
        {
            try
            {
                var from = slots.Min(slot => slot.Start).LocalDateTime.Date;
                var to = slots.Max(slot => slot.Start).LocalDateTime.Date.AddDays(1);
                var events = await _calendar.GetEventsAsync(new DateTimeOffset(from, TimeZoneInfo.Local.GetUtcOffset(from)),
                    new DateTimeOffset(to, TimeZoneInfo.Local.GetUtcOffset(to)), default);
                var orphans = events.Where(item => item.IsNekomataManaged && !tracked.Contains(item.Id) &&
                        slots.Any(slot => item.Subject.Trim().Equals(slot.Title, StringComparison.OrdinalIgnoreCase) &&
                                          Math.Abs((item.Start - slot.Start).TotalMinutes) < 1))
                    .ToList();
                foreach (var orphan in orphans)
                {
                    try
                    {
                        await _calendar.DeleteFocusEventAsync(orphan.Id);
                        result.Messages.Add($"↩ Also removed '{orphan.Subject}' at {orphan.Start.LocalDateTime:ddd HH:mm}, which Microsoft 365 created despite reporting an error.");
                    }
                    catch (Exception ex) { rollbackFailures.Add($"{orphan.Subject} at {orphan.Start.LocalDateTime:ddd HH:mm}: {ex.Message}"); }
                }
            }
            catch (Exception ex)
            {
                rollbackFailures.Add($"couldn't re-read the calendar to look for blocks created despite an error ({ex.Message}); check {string.Join(", ", slots.Select(slot => $"{slot.Title} {slot.Start.LocalDateTime:ddd HH:mm}"))}");
            }
        }
        if (rollbackFailures.Count > 0)
            result.Messages.Add("⚠ Rollback needs attention: " + string.Join("; ", rollbackFailures));
        return rollbackFailures.Count == 0;
    }

    private async Task CreateAsync(GuardianChange change, GuardianApplyResult result)
    {
        var parts = Parse(change.NewValue, 3);
        var requestedStart = ParseDate(parts[0]);
        var requestedEnd = ParseDate(parts[1]);
        var title = parts[2].Trim();
        ValidateRange(requestedStart, requestedEnd);

        var fitted = await FitIntoFreeWindowAsync(requestedStart, requestedEnd);
        // A negative EntityId points at a task created earlier in this same batch: -1 is the first new task.
        var taskId = change.EntityId > 0 ? change.EntityId
            : change.EntityId < 0 && -change.EntityId <= result.CreatedTaskIds.Count ? result.CreatedTaskIds[(int)(-change.EntityId) - 1]
            : 0;
        var marker = taskId > 0
            ? $"NEKOMATA:TASK:{taskId}"
            : $"NEKOMATA:GUARDIAN:{Guid.NewGuid():N}";
        var created = await _calendar.CreateFocusEventAsync(title, fitted.Start, fitted.End, marker);
        _undo.RecordCreated(created.Id, title, fitted.Start);

        result.Actions.Add(new GuardianAppliedAction
        {
            Type = "Calendar",
            Title = $"Scheduled {title}",
            Description = $"{fitted.Start:ddd dd MMM HH:mm}–{fitted.End:HH:mm}",
            EntityId = taskId > 0 ? taskId : null,
            ExternalId = created.Id,
            Operation = "Create",
            AfterState = JsonSerializer.Serialize(CalendarAuditSnapshot.From(created)),
            Reversible = !string.IsNullOrWhiteSpace(created.Id),
            IrreversibleReason = string.IsNullOrWhiteSpace(created.Id) ? "Microsoft 365 did not return an event ID." : null,
            Reason = change.Reason,
            Confidence = change.Confidence
        });

        if (fitted.Start != requestedStart || fitted.End != requestedEnd)
        {
            result.Messages.Add(
                $"ℹ Adjusted '{title}' from {requestedStart:HH:mm}–{requestedEnd:HH:mm} " +
                $"to the free window {fitted.Start:HH:mm}–{fitted.End:HH:mm}.");
        }
    }

    private async Task MoveAsync(GuardianChange change, GuardianApplyResult result)
    {
        var parts = Parse(change.NewValue, 2);
        var start = ParseDate(parts[0]);
        var end = ParseDate(parts[1]);
        ValidateRange(start, end);
        await EnsureNoProtectedConflictAsync(start, end, change.OldValue);
        var existing = await FindEventAsync(change.OldValue, start);
        var moved = await _calendar.MoveFocusEventAsync(change.OldValue, start, end);
        result.Actions.Add(new GuardianAppliedAction
        {
            Type = "Calendar",
            Title = $"Moved {moved.Subject}",
            Description = $"{start:ddd dd MMM HH:mm}–{end:HH:mm}",
            ExternalId = moved.Id,
            Operation = "Move",
            BeforeState = existing is null ? null : JsonSerializer.Serialize(CalendarAuditSnapshot.From(existing)),
            AfterState = JsonSerializer.Serialize(CalendarAuditSnapshot.From(moved)),
            Reversible = existing is not null && !string.IsNullOrWhiteSpace(moved.Id),
            IrreversibleReason = existing is null ? "The original calendar position could not be verified." : null,
            Reason = change.Reason,
            Confidence = change.Confidence
        });
    }

    private async Task<CalendarEvent?> FindEventAsync(string eventId, DateTimeOffset around)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(around.Date);
        var rangeStart = new DateTimeOffset(around.Date.AddDays(-7), offset);
        var rangeEnd = new DateTimeOffset(around.Date.AddDays(8), offset);
        return (await _calendar.GetEventsAsync(rangeStart, rangeEnd)).FirstOrDefault(item => item.Id == eventId);
    }

    private async Task<(DateTimeOffset Start, DateTimeOffset End)> FitIntoFreeWindowAsync(
        DateTimeOffset requestedStart,
        DateTimeOffset requestedEnd)
    {
        var events = await GetEventsForRangeAsync(requestedStart, requestedEnd);
        var occupied = events
            .Where(item => item.IsAllDay || (item.Start < requestedEnd && item.End > requestedStart))
            .OrderBy(item => item.Start)
            .ToList();

        var free = new List<(DateTimeOffset Start, DateTimeOffset End)>
        {
            (requestedStart, requestedEnd)
        };

        foreach (var item in occupied)
        {
            var busyStart = item.IsAllDay ? requestedStart : item.Start;
            var busyEnd = item.IsAllDay ? requestedEnd : item.End;
            free = free.SelectMany(segment => Subtract(segment, busyStart, busyEnd)).ToList();
        }

        var best = free
            .Where(segment => segment.End - segment.Start >= MinimumCreatedBlock)
            .OrderByDescending(segment => segment.End - segment.Start)
            .ThenBy(segment => segment.Start)
            .Select(segment => ((DateTimeOffset Start, DateTimeOffset End)?)segment)
            .FirstOrDefault();

        if (best is null)
        {
            var blockers = string.Join(", ", occupied.Select(item => $"'{item.Subject}'").Distinct());
            throw new InvalidOperationException(
                blockers.Length == 0
                    ? "No usable time remains in the proposed window."
                    : $"No free block of at least {MinimumCreatedBlock.TotalMinutes:0} minutes remains because it overlaps {blockers}.");
        }

        return best.Value;
    }

    private static IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> Subtract(
        (DateTimeOffset Start, DateTimeOffset End) segment,
        DateTimeOffset busyStart,
        DateTimeOffset busyEnd)
    {
        if (busyEnd <= segment.Start || busyStart >= segment.End)
        {
            yield return segment;
            yield break;
        }

        if (busyStart > segment.Start)
            yield return (segment.Start, busyStart);
        if (busyEnd < segment.End)
            yield return (busyEnd, segment.End);
    }

    private async Task EnsureNoProtectedConflictAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        string? movingEventId = null)
    {
        var events = await GetEventsForRangeAsync(start, end);
        var conflict = events.FirstOrDefault(item =>
            item.Id != movingEventId &&
            (item.IsAllDay || (item.Start < end && item.End > start)) &&
            !item.IsNekomataManaged);
        if (conflict is not null)
            throw new InvalidOperationException($"'{conflict.Subject}' is a protected calendar event and overlaps this time.");
    }

    private async Task<IReadOnlyList<CalendarEvent>> GetEventsForRangeAsync(
        DateTimeOffset start,
        DateTimeOffset end)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(start.Date);
        var dayStart = new DateTimeOffset(start.Date, offset);
        var rangeEnd = end.Date > start.Date ? new DateTimeOffset(end.Date.AddDays(1), offset) : dayStart.AddDays(1);
        return await _calendar.GetEventsAsync(dayStart, rangeEnd);
    }

    private static string Describe(GuardianChange change)
    {
        var parts = change.NewValue.Split('|', StringSplitOptions.TrimEntries);
        return parts.Length >= 3 ? $"'{parts[2]}'" : change.Property;
    }

    private static string[] Parse(string value, int count)
    {
        var parts = value.Split('|', count, StringSplitOptions.TrimEntries);
        if (parts.Length != count || parts.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("The proposed value must use start|end|title.");
        return parts;
    }

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"Invalid calendar time '{value}'.");

    private static void ValidateRange(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start)
            throw new InvalidOperationException("The block must end after it starts.");
        if (end - start > TimeSpan.FromHours(8))
            throw new InvalidOperationException("A focus block cannot be longer than eight hours.");
    }

    private sealed record CalendarAuditSnapshot(string Id, string Subject, DateTimeOffset Start, DateTimeOffset End)
    {
        public static CalendarAuditSnapshot From(CalendarEvent item) => new(item.Id, item.Subject, item.Start, item.End);
    }
}
