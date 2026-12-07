using System.Text;

namespace Nekomata.Core.Guardian.Anticipation;

/// <summary>
/// The Friday week-ahead risk scan: what next week is likely to catch you out, worst first, each with the thing to do
/// about it. Read-only: it suggests, it never books or moves anything. Pure, so it's tested.
/// </summary>
public static class WeekAhead
{
    public sealed record Meeting(string Title, DateTime Start, DateTime End, IReadOnlyList<string> Attendees, bool Busy = true);
    public sealed record Dated(string Title, DateTime When, string Note = "");
    public sealed record Inputs(
        DateTime Monday,
        TimeSpan DayStart,
        TimeSpan DayEnd,
        IReadOnlyList<Meeting> Meetings,
        IReadOnlyList<Dated> TasksDue,
        IReadOnlyList<Dated> DutiesDue,
        string? OwnDomain = null);

    public sealed record Risk(int Weight, DateTime? Day, string What, string Action);

    public const int ThinDayMinutes = 60;
    public static readonly TimeSpan PrepGap = TimeSpan.FromMinutes(15);

    public static IReadOnlyList<Risk> Scan(Inputs i)
    {
        var risks = new List<Risk>();
        var days = Enumerable.Range(0, 5).Select(d => i.Monday.Date.AddDays(d)).ToList();
        var friday = days[^1];
        var own = i.OwnDomain ?? OwnDomainOf(i.Meetings);
        var busy = i.Meetings.Where(m => m.Busy && m.End > m.Start).OrderBy(m => m.Start).ToList();

        foreach (var day in days)
        {
            var start = day + i.DayStart;
            var end = day + i.DayEnd;
            var today = busy.Where(m => m.Start < end && m.End > start).ToList();

            // Thin days: little time left for anything but meetings.
            var free = FreeMinutes(today, start, end);
            if (today.Count > 0 && free < ThinDayMinutes)
                risks.Add(new(60, day, $"{day:ddd} is nearly all meetings: {free} min free", "Move or decline one, or don't plan anything else that day"));

            // Meetings that matter with no time before them to prepare.
            foreach (var m in today.Where(m => Matters(m, own)))
            {
                var before = today.Where(o => o != m && o.End <= m.Start).Select(o => o.End).DefaultIfEmpty(start).Max();
                var first = before <= start;
                if (m.Start - (first ? start : before) >= PrepGap) continue;
                if (first && !External(m, own)) continue; // first thing internal: prep the day before is normal
                var why = External(m, own) ? "external people" : $"{m.Attendees.Count} people";
                risks.Add(new(55, day, $"{m.Title} ({day:ddd} {m.Start:HH:mm}, {why}) has no prep time before it",
                    first ? $"Prepare on {day.AddDays(day.DayOfWeek == DayOfWeek.Monday ? -3 : -1):ddd} afternoon" : "Book 30 min the day before to prepare"));
            }
        }

        foreach (var t in i.TasksDue.Where(InWeek)) risks.Add(new(50, t.When.Date, $"{t.Title} is due {t.When:ddd}{Note(t)}", "Make sure it has a block before then"));
        foreach (var d in i.DutiesDue.Where(InWeek)) risks.Add(new(40, d.When.Date, $"{d.Title} is due {d.When:ddd}", "Plan it in"));

        return risks.OrderByDescending(r => r.Weight).ThenBy(r => r.Day ?? DateTime.MinValue).ToList();

        bool InWeek(Dated d) => d.When.Date >= i.Monday.Date && d.When.Date <= friday;
    }

    public static string Text(IReadOnlyList<Risk> risks, DateTime monday, int max = 12)
    {
        var sb = new StringBuilder($"WEEK AHEAD · {monday:d MMM} to {monday.AddDays(4):d MMM}\n");
        if (risks.Count == 0) return sb.Append("\nNothing stands out. Calendar, promises, tasks and duties all look fine.").ToString();
        sb.AppendLine().AppendLine($"{risks.Count} thing{(risks.Count == 1 ? "" : "s")} worth sorting before Monday, worst first:").AppendLine();
        foreach (var r in risks.Take(max)) sb.AppendLine($"• {r.What}\n    → {r.Action}");
        if (risks.Count > max) sb.AppendLine($"…and {risks.Count - max} smaller ones.");
        return sb.Append("\nNothing has been booked or moved. Say \"week ahead\" to see this again.").ToString().TrimEnd();
    }

    public static int FreeMinutes(IEnumerable<Meeting> meetings, DateTime start, DateTime end)
    {
        var cursor = start;
        var free = TimeSpan.Zero;
        foreach (var m in meetings.OrderBy(m => m.Start))
        {
            var s = m.Start < start ? start : m.Start;
            var e = m.End > end ? end : m.End;
            if (e <= s) continue;
            if (s > cursor) free += s - cursor;
            if (e > cursor) cursor = e;
        }
        if (end > cursor) free += end - cursor;
        return (int)free.TotalMinutes;
    }

    // Worth preparing for: external people, or a bigger internal meeting. Routine internal calls aren't flagged.
    private static bool Matters(Meeting m, string? own) =>
        m.Attendees.Count > 0 && (External(m, own) || m.Attendees.Count >= 4);

    private static bool External(Meeting m, string? own) =>
        own is not null && m.Attendees.Any(a => a.Contains('@') && !a.EndsWith("@" + own, StringComparison.OrdinalIgnoreCase));

    private static string? OwnDomainOf(IEnumerable<Meeting> meetings) => meetings.SelectMany(m => m.Attendees)
        .Where(a => a.Contains('@')).Select(a => a[(a.IndexOf('@') + 1)..].ToLowerInvariant())
        .GroupBy(d => d).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

    private static string Note(Dated d) => string.IsNullOrWhiteSpace(d.Note) ? "" : $" ({d.Note})";
    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
}
