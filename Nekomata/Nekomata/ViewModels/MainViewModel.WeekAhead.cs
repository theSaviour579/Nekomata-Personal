using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Guardian.Anticipation;
using Nekomata.Core.Planning;
using Nekomata.Integrations.MicrosoftGraph.Calendar;
using Nekomata.Models.Planning;

namespace Nekomata.UI.ViewModels;

// The Friday week-ahead risk scan ("week ahead", or automatically on the last working day after 2pm, once). Reads next
// week's calendar, tasks and promises due, and duties, and puts one list in Needs you, worst first, each with what to do. It never books, moves or sends anything.
public partial class MainViewModel
{
    private DateTime _weekAheadDoneFor = DateTime.MinValue;
    private bool _weekAheadBusy;

    private async Task MaybeWeekAheadAsync(DateTimeOffset now)
    {
        var local = now.LocalDateTime;
        if (_weekAheadBusy || !FeatureOn("week-ahead") || !IsLastWorkingDayOfWeek(local.Date) || local.Hour < 14) return;
        var monday = WeekStart(local.Date).AddDays(7);
        if (_weekAheadDoneFor == monday || AttentionItems.Any(x => x.Key == $"weekahead:{monday:yyyyMMdd}")) { _weekAheadDoneFor = monday; return; }
        _weekAheadDoneFor = monday;
        await WeekAheadAsync(onDemand: false);
    }

    private async Task WeekAheadAsync(bool onDemand = true)
    {
        if (_weekAheadBusy) return;
        _weekAheadBusy = true;
        try
        {
            if (onDemand) Think("Looking over next week for anything that could catch you out");
            var today = DateTime.Today;
            var monday = WeekStart(today).AddDays(7);
            var hours = _services.GetRequiredService<WorkingDaySettings>();

            var offset = TimeZoneInfo.Local.GetUtcOffset(monday);
            var events = await SafeAsync(() => _services.GetRequiredService<ICalendarService>()
                .GetEventsAsync(new DateTimeOffset(monday, offset), new DateTimeOffset(monday.AddDays(5), offset)),
                (IReadOnlyList<Nekomata.Integrations.MicrosoftGraph.Models.CalendarEvent>)Array.Empty<Nekomata.Integrations.MicrosoftGraph.Models.CalendarEvent>());
            var meetings = events
                .Where(e => !e.IsAllDay && !e.IsCancelled && !e.IsNekomataManaged && !e.ResponseStatus.Equals("declined", StringComparison.OrdinalIgnoreCase))
                .Select(e => new WeekAhead.Meeting(CleanCalendarObjectiveTitle(e.Subject), e.Start.LocalDateTime, e.End.LocalDateTime, e.Attendees,
                    !e.ShowAs.Equals("free", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            var tasks = Workspace.Tasks.Where(t => !t.Completed && !t.IsCompleted && t.DueAt is not null)
                .Select(t => new WeekAhead.Dated(t.Title, t.DueAt!.Value, t.Source.Contains("promise", StringComparison.OrdinalIgnoreCase) ? "a promise" : "")).ToList();
            var duties = Duties.Where(d => d.Enabled).Select(d => new WeekAhead.Dated(d.Name, DutySchedule.NextDue(d, today))).ToList();
            var risks = WeekAhead.Scan(new(monday, hours.StartTime, hours.EndTime, meetings, tasks, duties));
            var text = WeekAhead.Text(risks, monday);
            if (onDemand) ShowPaletteResponse(text);
            if (risks.Count > 0)
                RaiseAttention($"weekahead:{monday:yyyyMMdd}", "Week ahead", risks[0].Weight >= 70 ? "Warning" : "Info",
                    $"Week ahead: {risks.Count} thing{(risks.Count == 1 ? "" : "s")} to sort before Monday", text, "week_ahead");
            var spoken = risks.Count == 0 ? "Next week looks clear." :
                $"{risks.Count} thing{(risks.Count == 1 ? "" : "s")} worth sorting before Monday. The first: {risks[0].What}.";
            await SpeakGuardianAsync(spoken, onDemand);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Week ahead failed safely: {ex.Message}");
            if (onDemand) await RespondAndSpeakAsync($"I couldn't put the week ahead together: {ex.GetBaseException().Message}");
        }
        finally { _weekAheadBusy = false; }
    }
}
