using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Documents;
using Nekomata.Core.Planning;
using Nekomata.Data.Repositories;
using Nekomata.Models.Planning;

namespace Nekomata.UI.ViewModels;

// Back from leave (settings: "leave-handover"). On the first working day after leave in the calendar, once: what's due
// today, today's meetings, a reminder about the out-of-office, then the usual
// catch-up across the whole time away. "While I was away" / "back from leave" shows it again. Read-only.
public partial class MainViewModel
{
    private DateTime _backFromLeaveCheckedOn = DateTime.MinValue;
    private DateTime _backFromLeaveFailuresOn = DateTime.MinValue;
    private int _backFromLeaveFailures;

    private async Task MaybeWelcomeBackFromLeaveAsync(DateTimeOffset now)
    {
        if (!FeatureOn("leave-handover") || _backFromLeaveCheckedOn == now.Date || now.Hour < 7 || _awaySince is not null) return;
        _backFromLeaveCheckedOn = now.Date;
        try
        {
            var leave = LeaveHandover.JustBack(await PastLeaveAsync(), now.Date);
            if (leave is null) return;
            var events = _services.GetRequiredService<IWorkdayEventRepository>();
            if (await events.ExistsAsync("BackFromLeave", leave.Key)) return;
            await RecordWorkdayEventAsync(new Nekomata.Models.Guardian.WorkdayEvent
            {
                EventType = "BackFromLeave", Category = "Leave", Title = "Back from leave", Narrative = $"Back after {leave.Range}.",
                ExternalId = leave.Key, Significance = 50
            });
            await BackFromLeaveAsync(leave);
        }
        catch (Exception ex)
        {
            // Don't lose the day to one bad call (e.g. the calendar not ready straight after sign-in or VPN): try again on
            // the next tick, up to 5 times, then say so instead of failing silently.
            System.Diagnostics.Debug.WriteLine($"Back-from-leave check failed safely: {ex.Message}");
            if (_backFromLeaveFailuresOn != now.Date) { _backFromLeaveFailuresOn = now.Date; _backFromLeaveFailures = 0; }
            if (++_backFromLeaveFailures < 5) _backFromLeaveCheckedOn = DateTime.MinValue;
            else Think($"Couldn't check whether you're back from leave ({ex.Message}). Say \"back from leave\" to run it.");
        }
    }

    private async Task<IReadOnlyList<LeaveHandover.Period>> PastLeaveAsync()
    {
        var today = DateTime.Today;
        var start = today.AddDays(-35);
        var offset = TimeZoneInfo.Local.GetUtcOffset(start);
        var items = await _services.GetRequiredService<Nekomata.Integrations.MicrosoftGraph.Calendar.ICalendarService>()
            .GetEventsAsync(new DateTimeOffset(start, offset), new DateTimeOffset(today.AddDays(1), offset));
        return LeaveHandover.Detect(items.Where(e => !e.IsCancelled)
            .Select(e => new LeaveHandover.CalendarItem(e.Subject, e.Start.LocalDateTime, e.End.LocalDateTime, e.IsAllDay, e.ShowAs)), start);
    }

    /// <summary>"While I was away": the most recent leave that has ended.</summary>
    private async Task BackFromLeaveOnDemandAsync()
    {
        var leave = await SafeAsync(async () => (await PastLeaveAsync()).Where(p => p.Back <= DateTime.Today).OrderByDescending(p => p.Last).FirstOrDefault(),
            (LeaveHandover.Period?)null);
        if (leave is null) { await WhatDidIMissAsync(); return; }
        await BackFromLeaveAsync(leave);
    }

    private async Task BackFromLeaveAsync(LeaveHandover.Period leave)
    {
        var now = DateTimeOffset.Now;
        var lines = new List<string> { $"Welcome back. You were away {leave.Range}." };


        var due = Workspace.Tasks.Where(t => !t.Completed && !t.IsCompleted && t.DueAt is { } d && d.Date <= DateTime.Today).OrderBy(t => t.DueAt).ToList();
        foreach (var t in due.Take(5)) lines.Add($"{(t.DueAt!.Value.Date < DateTime.Today ? "Overdue" : "Due today")}: {t.Title}");
        if (due.Count > 5) lines.Add($"…and {due.Count - 5} more due or overdue");

        var meetings = CalendarEvents.Where(e => !e.IsAllDay && !e.IsNekomataManaged && !e.IsCancelled && e.Attendees.Count > 0 &&
                                                 e.Start.Date == now.Date && e.End > now).OrderBy(e => e.Start).ToList();
        if (meetings.Count > 0) lines.Add($"Today: {meetings.Count} meeting{(meetings.Count == 1 ? "" : "s")}, first {CleanCalendarObjectiveTitle(meetings[0].Subject)} at {meetings[0].Start.LocalDateTime:HH:mm}");
        lines.Add("If your out-of-office reply is still on, turn it off");

        var hours = _services.GetRequiredService<WorkingDaySettings>();
        var since = new DateTimeOffset(LeaveHandover.PreviousWorkingDay(leave.First) + hours.EndTime);
        await WhatDidIMissAsync(since, onDemand: true, label: "the leave", leftOff: lines, leftOffTitle: "BACK FROM LEAVE");

    }
}
