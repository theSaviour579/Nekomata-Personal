using System.Text;
using System.Text.RegularExpressions;
using Nekomata.Core.Documents;

namespace Nekomata.Core.Planning;

/// <summary>
/// Leave in your calendar (all-day "Annual leave", "Holiday", "Off", or anything marked out of office) and the
/// handover you should leave behind. A few working days before, Guardian offers to start one, drafted from where things
/// are now: what falls due while you're away, meetings that need declining or covering, projects, what you're waiting on,
/// and duties in that window. It's a draft with blanks for who covers what;
/// nothing is sent, declined or set. Pure, so it's tested.
/// </summary>
public static partial class LeaveHandover
{
    public sealed record CalendarItem(string Subject, DateTime Start, DateTime End, bool AllDay, string ShowAs);
    public sealed record Period(DateTime First, DateTime Last, string Label)
    {
        /// <summary>The first working day after the leave.</summary>
        public DateTime Back => NextWorkingDay(Last);
        public string Range => First == Last ? $"{First:ddd d MMM}" : $"{First:ddd d MMM} to {Last:ddd d MMM}";
        public string Key => $"leave:{First:yyyyMMdd}";
    }

    public static IReadOnlyList<Period> Detect(IEnumerable<CalendarItem> items, DateTime today)
    {
        var days = new SortedDictionary<DateTime, string>();
        foreach (var e in items.Where(IsLeave))
            for (var d = e.Start.Date; d < (e.End.Date > e.Start.Date ? e.End.Date : e.Start.Date.AddDays(1)); d = d.AddDays(1))
                if (IsWorkingDay(d) && d >= today.Date) days.TryAdd(d, e.Subject.Trim());

        var periods = new List<Period>();
        foreach (var (day, label) in days)
        {
            // Consecutive working days, bridging weekends, make one period.
            if (periods.Count > 0 && NextWorkingDay(periods[^1].Last) == day) periods[^1] = periods[^1] with { Last = day };
            else periods.Add(new Period(day, day, label));
        }
        return periods;
    }

    public static bool IsLeave(CalendarItem e)
    {
        if (BankHolidayRegex().IsMatch(e.Subject)) return false;
        if (e.ShowAs.Equals("oof", StringComparison.OrdinalIgnoreCase) && (e.AllDay || e.End - e.Start >= TimeSpan.FromHours(6))) return true;
        return e.AllDay && LeaveRegex().IsMatch(e.Subject);
    }

    /// <summary>Offer it within three working days of the leave starting (and not once it's started).</summary>
    public static bool PromptDue(Period p, DateTime today) =>
        today.Date < p.First && WorkingDaysBetween(today.Date, p.First) <= 3;

    public sealed record Item(string Title, DateTime? When = null, string Note = "");
    public sealed record Inputs(
        Period Leave,
        string Name,
        IReadOnlyList<Item> DueWhileAway,
        IReadOnlyList<Item> Meetings,
        IReadOnlyList<Item> Projects,
        IReadOnlyList<Item> WaitingOn,
        IReadOnlyList<Item> Other);

    public static IReadOnlyList<DocBlock> Document(Inputs i)
    {
        var b = new List<DocBlock>
        {
            new("Title", $"Handover: {i.Name} on leave"),
            new("Subtitle", $"Away {i.Leave.Range} · back {i.Leave.Back:ddd d MMM}"),
            new("Normal", $"Drafted by Guardian on {DateTime.Now:ddd d MMM HH:mm} from the calendar and open work. Fill in the blanks (who covers what) and add anything only you know before sending.")
        };
        void Section(string title, IEnumerable<string> lines, string empty)
        {
            b.Add(new("Heading1", title));
            var list = lines.ToList();
            if (list.Count == 0) b.Add(new("Normal", empty));
            foreach (var l in list) b.Add(new("Normal", "• " + l));
        }
        Section("Due while I'm away", i.DueWhileAway.OrderBy(x => x.When).Select(x => $"{x.Title}{When(x)}{Note(x)} · Covered by: ______"), "Nothing falls due.");
        Section("Meetings while I'm away", i.Meetings.OrderBy(x => x.When).Select(x => $"{x.Title}{When(x)}{Note(x)} · Decline / someone to attend: ______"), "None booked.");
        Section("Projects", i.Projects.Select(x => $"{x.Title}{Note(x)} · Next step while I'm away: ______"), "No active projects.");
        Section("Waiting on others", i.WaitingOn.Select(x => $"{x.Title}{Note(x)}"), "Nothing outstanding.");
        if (i.Other.Count > 0) Section("Also in that window", i.Other.OrderBy(x => x.When).Select(x => $"{x.Title}{When(x)}{Note(x)}"), "");
        b.Add(new("Heading1", "Before I go"));
        foreach (var l in new[] { "Out-of-office reply set, saying who to contact", "Meetings above declined or covered", "Team told where this handover is", "Anything urgent passed on in person" })
            b.Add(new("Normal", "☐ " + l));
        return b;
    }

    public static string Summary(Inputs i) =>
        $"Handover drafted for {i.Leave.Range}: {i.DueWhileAway.Count} thing{S(i.DueWhileAway.Count)} due while you're away, " +
        $"{i.Meetings.Count} meeting{S(i.Meetings.Count)} to decline or cover, {i.Projects.Count} project{S(i.Projects.Count)}.";

    public static string PlainText(IEnumerable<DocBlock> blocks)
    {
        var sb = new StringBuilder();
        foreach (var block in blocks)
            sb.AppendLine(block.Style switch { "Title" => block.Text.ToUpperInvariant(), "Heading1" => "\n" + block.Text.ToUpperInvariant(), _ => block.Text });
        return sb.ToString().Trim();
    }

    // ---- Back from leave -------------------------------------------------------------------------------------------

    /// <summary>The leave you have just come back from: the period whose first working day back is today.</summary>
    public static Period? JustBack(IEnumerable<Period> periods, DateTime today) =>
        periods.Where(p => p.Back == today.Date).OrderByDescending(p => p.Last).FirstOrDefault();

    public static DateTime PreviousWorkingDay(DateTime d)
    {
        var prev = d.Date.AddDays(-1);
        while (!IsWorkingDay(prev)) prev = prev.AddDays(-1);
        return prev;
    }

    public static bool IsWorkingDay(DateTime d) => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    public static DateTime NextWorkingDay(DateTime d)
    {
        var next = d.Date.AddDays(1);
        while (!IsWorkingDay(next)) next = next.AddDays(1);
        return next;
    }

    public static int WorkingDaysBetween(DateTime from, DateTime to)
    {
        var n = 0;
        for (var d = from.Date.AddDays(1); d <= to.Date; d = d.AddDays(1)) if (IsWorkingDay(d)) n++;
        return n;
    }

    private static string When(Item x) => x.When is { } w ? $" · {w:ddd d MMM}{(w.TimeOfDay == TimeSpan.Zero ? "" : $" {w:HH:mm}")}" : "";
    private static string Note(Item x) => string.IsNullOrWhiteSpace(x.Note) ? "" : $" · {x.Note}";
    private static string S(int n) => n == 1 ? "" : "s";

    [GeneratedRegex(@"\b(annual leave|a/?l|leave|holiday|holidays|hols|vacation|day off|days off|off work|out of office|ooo|pto|time off|off)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeaveRegex();


    [GeneratedRegex(@"\b((bank|public) holiday|off[- ]?site|kick[- ]?off|sign[- ]?off|cut[- ]?off)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BankHolidayRegex();
}
