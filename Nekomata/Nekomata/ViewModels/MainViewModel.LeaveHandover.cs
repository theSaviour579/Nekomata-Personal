using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Documents;
using Nekomata.Core.Planning;
using Nekomata.Integrations.MicrosoftGraph.Calendar;
using Nekomata.Integrations.MicrosoftGraph.Mail;

namespace Nekomata.UI.ViewModels;

// Leave handover (settings: "leave-handover"). Once a working day Guardian looks three weeks ahead for leave in the
// calendar; within three working days of it, Needs you offers to start the handover. Opening it, or "prepare my
// handover", drafts a Word document from where things are now and an Outlook draft with the same text (no recipients),
// with blanks for who covers what. Nothing is sent, declined or set: the out-of-office and meetings are on the checklist.
public partial class MainViewModel
{
    private DateTime _leaveCheckedOn = DateTime.MinValue;
    private bool _handoverBusy;

    private static string HandoverFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Nekomata Personal", "Handovers");

    private async Task<IReadOnlyList<LeaveHandover.Period>> UpcomingLeaveAsync(int days = 21)
    {
        var today = DateTime.Today;
        var offset = TimeZoneInfo.Local.GetUtcOffset(today);
        var events = await _services.GetRequiredService<ICalendarService>()
            .GetEventsAsync(new DateTimeOffset(today, offset), new DateTimeOffset(today.AddDays(days), offset));
        return LeaveHandover.Detect(events.Where(e => !e.IsCancelled)
            .Select(e => new LeaveHandover.CalendarItem(e.Subject, e.Start.LocalDateTime, e.End.LocalDateTime, e.IsAllDay, e.ShowAs)), today);
    }

    private async Task MaybeOfferLeaveHandoverAsync(DateTimeOffset now)
    {
        if (!FeatureOn("leave-handover") || _leaveCheckedOn == now.Date || now.Hour < 9) return;
        _leaveCheckedOn = now.Date;
        try
        {
            foreach (var leave in (await UpcomingLeaveAsync()).Where(p => LeaveHandover.PromptDue(p, now.Date)))
            {
                if (AttentionItems.Any(x => x.Key == leave.Key)) continue;
                var days = LeaveHandover.WorkingDaysBetween(now.Date, leave.First);
                RaiseAttention(leave.Key, "Leave", "Warning", $"You're off {leave.Range}: start your handover?",
                    $"{(days <= 1 ? "Your leave starts next working day" : $"{days} working days until your leave")} ({leave.Label}). " +
                    "Open to draft the handover from where things are now: what's due while you're away, meetings to decline or cover, projects and what you're waiting on.",
                    "leave_handover", leave.First.ToString("yyyy-MM-dd"));
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Leave check failed safely: {ex.Message}"); }
    }

    private async Task PrepareHandoverAsync(string? firstDay = null)
    {
        if (_handoverBusy) return;
        _handoverBusy = true;
        try
        {
            Think("Drafting your handover from where things are now");
            var periods = await UpcomingLeaveAsync(60);
            var leave = DateTime.TryParse(firstDay, out var f) ? periods.FirstOrDefault(p => p.First == f.Date) : periods.FirstOrDefault();
            if (leave is null)
            {
                await RespondAndSpeakAsync("I can't see any leave in your calendar in the next two months. Add it as an all-day event, such as Annual leave, and ask again.");
                return;
            }
            var from = leave.First;
            var to = leave.Last.AddDays(1);

            var due = Workspace.Tasks.Where(t => !t.Completed && !t.IsCompleted && t.DueAt is { } d && d.Date >= DateTime.Today && d < leave.Back)
                .Select(t => new LeaveHandover.Item(t.Title, t.DueAt, t.Source.Contains("promise", StringComparison.OrdinalIgnoreCase) ? "a promise" : ""))
                .ToList();

            var offset = TimeZoneInfo.Local.GetUtcOffset(from);
            var events = await SafeAsync(() => _services.GetRequiredService<ICalendarService>()
                .GetEventsAsync(new DateTimeOffset(from, offset), new DateTimeOffset(to, offset)),
                (IReadOnlyList<Nekomata.Integrations.MicrosoftGraph.Models.CalendarEvent>)Array.Empty<Nekomata.Integrations.MicrosoftGraph.Models.CalendarEvent>());
            var meetings = events.Where(e => !e.IsAllDay && !e.IsCancelled && !e.IsNekomataManaged && e.Attendees.Count > 0 &&
                                             !e.ResponseStatus.Equals("declined", StringComparison.OrdinalIgnoreCase))
                .Select(e => new LeaveHandover.Item(CleanCalendarObjectiveTitle(e.Subject), e.Start.LocalDateTime,
                    e.IsOrganizer ? "you organised it" : string.IsNullOrWhiteSpace(e.Organiser) ? "" : $"from {e.Organiser}"))
                .ToList();

            var projects = Workspace.Projects.Where(p => !p.Status.Equals("Completed", StringComparison.OrdinalIgnoreCase) &&
                                                         !p.Status.Equals("Closed", StringComparison.OrdinalIgnoreCase) &&
                                                         !p.Status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase))
                .Select(p => new LeaveHandover.Item(p.Name, p.DueAt,
                    string.Join(" · ", new[] { $"{p.ProgressPercent}%", p.AtRisk ? "at risk" : "", string.IsNullOrWhiteSpace(p.NextAction) ? "" : $"next: {p.NextAction}" }.Where(s => s.Length > 0))))
                .ToList();

            var waiting = Workspace.Tasks.Where(t => !t.Completed && !t.IsCompleted && !string.IsNullOrWhiteSpace(t.BlockingReason))
                    .Select(t => new LeaveHandover.Item(t.Title, null, $"blocked: {t.BlockingReason}"))
                .Take(15).ToList();

            var other = Duties.Where(d => d.Enabled).Select(d => (d.Name, Due: DutySchedule.NextDue(d, DateTime.Today)))
                .Where(x => x.Due >= from && x.Due < leave.Back).Select(x => new LeaveHandover.Item($"Duty: {x.Name}", x.Due))
                .ToList();

            var inputs = new LeaveHandover.Inputs(leave, UserFirstName, due, meetings, projects, waiting, other);
            var blocks = LeaveHandover.Document(inputs);
            var text = LeaveHandover.PlainText(blocks);

            string? file = null;
            try
            {
                Directory.CreateDirectory(HandoverFolder);
                file = Path.Combine(HandoverFolder, $"Handover {leave.First:yyyy-MM-dd}.docx");
                if (File.Exists(file)) file = Path.Combine(HandoverFolder, $"Handover {leave.First:yyyy-MM-dd} ({DateTime.Now:HHmm}).docx");
                File.WriteAllBytes(file, SimpleDocx.Write(blocks));
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Handover document not saved: {ex.Message}"); file = null; }

            var drafted = await SafeAsync(async () =>
            {
                await _services.GetRequiredService<IEmailService>().CreateNewDraftAsync([], $"Handover: {UserFirstName} away {leave.Range}", text);
                return true;
            }, false);

            ResolveAttention(leave.Key);
            RecordDone($"Drafted your handover for {leave.Range}.");
            ShowPaletteResponse(LeaveHandover.Summary(inputs) +
                (file is null ? "" : $"\n\nWord document: {file} (opened)") +
                (drafted ? "\nAn Outlook draft with the same text is in Drafts, with no recipients." : "") +
                "\n\nFill in who covers what, then send it yourself. I haven't sent anything, declined any meetings or set your out-of-office.\n\n" + text);
            await SpeakGuardianAsync(LeaveHandover.Summary(inputs));
        }
        catch (Exception ex)
        {
            await RespondAndSpeakAsync($"I couldn't draft the handover: {ex.GetBaseException().Message}");
        }
        finally { _handoverBusy = false; }
    }
}
