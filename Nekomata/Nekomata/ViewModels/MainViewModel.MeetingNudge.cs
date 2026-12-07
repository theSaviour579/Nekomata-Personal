using Nekomata.Core.Guardian.Anticipation;
using Nekomata.Core.Guardian.Autopilot;
using Nekomata.UI.Windows;

namespace Nekomata.UI.ViewModels;

// "You're due in…" (settings: "meeting-nudge"). Two minutes before a meeting with people, a silent card with Join and a
// line from the prep brief; once more if an online meeting started a couple of minutes ago and he's not on a call.
// Read-only: it only opens the meeting link when he presses Join. The spoken 5-minute brief is now its own switch
// ("spoken-meeting-brief"), off by default because the user works in an open office.
public partial class MainViewModel
{
    private readonly HashSet<string> _meetingNudgesShown = new(StringComparer.Ordinal);
    private MeetingNudgeWindow? _meetingNudgeWindow;

    private void EvaluateMeetingNudge()
    {
        try
        {
            if (!FeatureOn("meeting-nudge") || !CalendarLoaded) return;
            var now = DateTimeOffset.Now;
            var away = CalendarEvents.Any(e => e.IsNekomataManaged && !e.IsAllDay && e.Start <= now && e.End > now && LocationBlocks.IsLocation(e.Subject));
            var nudge = MeetingNudge.Next(CalendarEvents, now, _meetingNudgesShown, onCall: LiveCallReason() is not null, awayAtLocation: away);
            if (nudge is null) return;
            _meetingNudgesShown.Add(nudge.Key);
            if (nudge.Kind == MeetingNudge.Kind.Late) _meetingNudgesShown.Add(MeetingNudge.Key(nudge.Meeting, MeetingNudge.Kind.Soon));

            var m = nudge.Meeting;
            var title = CleanCalendarObjectiveTitle(m.Subject);
            var where = !string.IsNullOrWhiteSpace(m.OnlineMeetingUrl) ? (away ? "Teams · you're away, so join from your phone if you need to" : "Teams")
                : string.IsNullOrWhiteSpace(m.Location) ? "" : m.Location.Trim();
            var detail = $"{m.Start.LocalDateTime:HH:mm}–{m.End.LocalDateTime:HH:mm}" + (where.Length > 0 ? $" · {where}" : "") +
                         (string.IsNullOrWhiteSpace(m.Organiser) || m.IsOrganizer ? "" : $" · {m.Organiser}");
            var prep = AttentionItems.FirstOrDefault(x => x.Key == MeetingPreparationPolicy.Key(m))?.Detail ?? "";
            var hint = FirstUsefulLine(prep);

            _meetingNudgeWindow?.Close();
            _meetingNudgeWindow = new MeetingNudgeWindow(
                nudge.Kind == MeetingNudge.Kind.Late ? "MEETING · STARTED" : "MEETING · DUE",
                MeetingNudge.Headline(nudge, now, title), detail, hint,
                away ? null : m.OnlineMeetingUrl, m.WebLink, nudge.Kind == MeetingNudge.Kind.Late,
                nudge.Kind == MeetingNudge.Kind.Late ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(6));
            _meetingNudgeWindow.Closed += (_, _) => _meetingNudgeWindow = null;
            _meetingNudgeWindow.Show();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Meeting nudge failed safely: {ex.Message}"); }

        static string FirstUsefulLine(string text)
        {
            var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.TrimStart('•', '-', '*', ' '))
                .FirstOrDefault(l => l.Length > 12 && !l.All(c => char.IsUpper(c) || !char.IsLetter(c))) ?? "";
            return line.Length <= 160 ? line : line[..159].TrimEnd() + "…";
        }
    }
}
