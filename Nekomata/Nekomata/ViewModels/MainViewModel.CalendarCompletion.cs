using Microsoft.Extensions.DependencyInjection;
using Nekomata.Integrations.MicrosoftGraph.Calendar;
using Nekomata.Integrations.MicrosoftGraph.Models;
using Nekomata.Models.Missions;

namespace Nekomata.UI.ViewModels;

public partial class MainViewModel
{
    private async Task<string?> ReconcileCompletedCalendarMissionAsync(
        Mission mission,
        DateTimeOffset completedAt)
    {
        var calendar = _services.GetRequiredService<ICalendarService>();
        // Read the calendar fresh: the cached list is often out of date by now (autopilot moves blocks, and a block
        // booked this morning may have been pulled forward), and a stale start/end meant nothing was shortened.
        var events = await FreshCalendarForCompletionAsync(calendar, completedAt);

        // Blocks later on for the same task are no longer needed once it's done.
        var removed = new List<CalendarEvent>();
        foreach (var later in events.Where(e => e.Start >= completedAt && (IsBlockForMission(e, mission, exactTitle: true) ||
            (e.Id == mission.SourceRecordId && IsBlockForMission(e, mission, exactTitle: false)))).ToList())
        {
            await calendar.DeleteFocusEventAsync(later.Id);
            removed.Add(later);
        }
        var removedNote = removed.Count switch
        {
            0 => "",
            1 => $" Removed the later block at {removed[0].Start.LocalDateTime:ddd HH:mm} as it's no longer needed.",
            _ => $" Removed {removed.Count} later blocks for it as they're no longer needed."
        };
        if (removed.Count > 0) _autopilotLastReplan = DateTimeOffset.MinValue;

        events = events.Where(e => removed.All(r => r.Id != e.Id)).ToList();
        var calendarEvent = FindCalendarEventForMission(mission, completedAt, events);
        if (calendarEvent is null || !calendarEvent.IsNekomataManaged ||
            completedAt <= calendarEvent.Start || completedAt >= calendarEvent.End)
            return removedNote.Length == 0 ? null : removedNote.Trim();

        // Finished within a couple of minutes of the start: there's nothing worth keeping, so remove the block.
        string message;
        if (completedAt - calendarEvent.Start < TimeSpan.FromMinutes(2))
        {
            await calendar.DeleteFocusEventAsync(calendarEvent.Id);
            message = "Calendar block removed as it was done straight away." + removedNote;
        }
        else
        {
            await calendar.MoveFocusEventAsync(calendarEvent.Id, calendarEvent.Start, completedAt);
            message = $"Calendar block shortened to {completedAt.LocalDateTime:HH:mm}." + removedNote;
        }
        _autopilotLastReplan = DateTimeOffset.MinValue; // the Now card and ring pick up the change on the next tick
        var next = events
            .Where(item => item.Start >= calendarEvent.End && item.IsNekomataManaged && !item.IsAllDay)
            .OrderBy(item => item.Start)
            .FirstOrDefault();

        var bestUnscheduled = Workspace.RankedMissionCandidates
            .Where(item => item.TaskId != mission.TaskId &&
                           !CalendarTitlesMatch(calendarEvent.Subject, item.Title))
            .OrderByDescending(item => item.RequiresImmediateAttention)
            .ThenBy(item => item.Rank)
            .ThenByDescending(item => item.Score)
            .FirstOrDefault();

        if (next is not null)
        {
            var nextCandidate = Workspace.RankedMissionCandidates.FirstOrDefault(item =>
                CalendarTitlesMatch(next.Subject, item.Title) ||
                (ResolveCalendarTaskId(next) is long taskId && item.TaskId == taskId));
            var duration = next.End - next.Start;
            var proposedEnd = completedAt + duration;
            var protectedConflict = events.Any(item =>
                item.Id != next.Id && !item.IsNekomataManaged &&
                (item.IsAllDay || item.Start < proposedEnd && item.End > completedAt));

            if (!protectedConflict && nextCandidate is not null &&
                (bestUnscheduled is null || nextCandidate.Score >= bestUnscheduled.Score))
            {
                await calendar.MoveFocusEventAsync(next.Id, completedAt, proposedEnd);
                return $"{message} Guardian pulled '{CleanCalendarObjectiveTitle(next.Subject)}' forward to {completedAt.LocalDateTime:HH:mm}.";
            }
        }

        return bestUnscheduled is null
            ? message
            : $"{message} Guardian recommends '{bestUnscheduled.Title}' for the newly available time.";
    }

    private CalendarEvent? FindCalendarEventForMission(Mission mission, DateTimeOffset completedAt, IReadOnlyList<CalendarEvent> events)
    {
        if (!string.IsNullOrWhiteSpace(mission.SourceRecordId))
        {
            var byId = events.FirstOrDefault(item => item.Id == mission.SourceRecordId);
            if (byId is not null) return byId;
        }

        return events.FirstOrDefault(item =>
            item.Start <= completedAt && item.End > completedAt && IsBlockForMission(item, mission, exactTitle: false));
    }

    /// <summary>A Guardian focus block for this mission's task: the task id in the block, or the title. Deleting later
    /// blocks needs the exact title (or the id); the running block can match loosely as before. Worked records are never
    /// touched.</summary>
    private static bool IsBlockForMission(CalendarEvent item, Mission mission, bool exactTitle)
    {
        if (!item.IsNekomataManaged || item.IsAllDay || item.IsCancelled ||
            item.BodyPreview.Contains("NEKOMATA:WORKED", StringComparison.OrdinalIgnoreCase)) return false;
        if (mission.TaskId is long taskId && ResolveCalendarTaskId(item) == taskId) return true;
        if (!exactTitle) return CalendarTitlesMatch(item.Subject, mission.Title);
        static string Key(string v) => new(CleanCalendarObjectiveTitle(v).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var a = Key(item.Subject);
        return a.Length >= 4 && a == Key(mission.Title);
    }

    private async Task<IReadOnlyList<CalendarEvent>> FreshCalendarForCompletionAsync(ICalendarService calendar, DateTimeOffset completedAt)
    {
        try
        {
            var dayStart = new DateTimeOffset(completedAt.LocalDateTime.Date, TimeZoneInfo.Local.GetUtcOffset(completedAt.LocalDateTime.Date));
            return (await calendar.GetEventsAsync(dayStart, dayStart.AddDays(14))).Where(e => !e.IsCancelled).ToList();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Fresh calendar read for completion failed, using the cached list: {ex.Message}");
            return CalendarEvents.ToList();
        }
    }
}
