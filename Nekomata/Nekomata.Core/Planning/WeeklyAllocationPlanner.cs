using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Nekomata.Integrations.MicrosoftGraph.Models;

namespace Nekomata.Core.Planning;

/// <summary>Weekly allocation settings. The reactive reserve is a share of the time left after meetings, kept free for
/// tickets, calls and walk-ups.</summary>
public sealed record WeeklyPlanOptions
{
    public int ReactivePercent { get; init; } = 25;
    public TimeSpan MinimumBlock { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan MaximumBlock { get; init; } = TimeSpan.FromMinutes(90);
    /// <summary>Breathing room after each meeting (Autopilot's meeting buffer).</summary>
    public TimeSpan MeetingBuffer { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>At most this much of one item on one day, so a large task doesn't swallow a whole day.</summary>
    public TimeSpan MaximumPerItemPerDay { get; init; } = TimeSpan.FromMinutes(180);
    /// <summary>Hours Autopilot has learnt to avoid starting focus work in.</summary>
    public IReadOnlySet<int> AvoidHours { get; init; } = new HashSet<int>();
}

/// <summary>One working day: its hours and lunch, in local time.</summary>
public sealed record WorkingWindow(DateOnly Day, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset? LunchStart = null, TimeSpan Lunch = default);

/// <summary>Actionable work to place, in the order the existing ranking put it (the actionability gate has already run).
/// <paramref name="RemainingMinutes"/> is the remaining calendar requirement; <paramref name="Why"/> is the ranking's own reason.</summary>
public sealed record WeeklyWorkItem(string Key, long? TaskId, long? ProjectId, string Title, int RemainingMinutes, double Score,
    DateTime? DueAt, DateOnly? EarliestDay, bool IsFollowUp, string Why);

public sealed record PlannedFocusBlock(string Key, long? TaskId, long? ProjectId, string Title, DateTimeOffset Start, DateTimeOffset End,
    int Part, int Parts, string Why)
{
    public int Minutes => (int)(End - Start).TotalMinutes;
    public string Label => Parts > 1 ? $"{Title} ({Part}/{Parts})" : Title;
}

public sealed record UnscheduledWork(string Key, string Title, int RemainingMinutes, string Reason);

public sealed record DayCapacity(DateOnly Day, int WorkingMinutes, int MeetingMinutes, int ReactiveMinutes, int ExistingFocusMinutes, int PlannedMinutes)
{
    public int SpareMinutes => Math.Max(0, WorkingMinutes - MeetingMinutes - ReactiveMinutes - ExistingFocusMinutes - PlannedMinutes);
}

public sealed record WeeklyPlan(IReadOnlyList<PlannedFocusBlock> Blocks, IReadOnlyList<UnscheduledWork> Unscheduled,
    IReadOnlyList<DayCapacity> Days, IReadOnlyList<string> Priorities, string Fingerprint);

/// <summary>A Guardian focus block in the way of a requested meeting, and where it could go instead.</summary>
public sealed record MovableBlock(string Title, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset? MoveTo);

/// <summary>
/// The weekly plan: actionable work, already ranked by the existing mission ranking (value, urgency, risk, deadlines,
/// effort; actionability gate and ownership applied before), placed into free working time around meetings, lunch and
/// existing focus blocks, keeping the reactive reserve free. Large tasks are split into focus blocks; work already in the
/// calendar is subtracted first so nothing is allocated twice; neighbouring blocks stay with the same task or project
/// where the ranking allows. Pure: the calendar is changed only through the existing review and approval.
/// </summary>
public static partial class WeeklyAllocationPlanner
{
    private const int ContinuityWindow = 3;

    public static WeeklyPlan Plan(IReadOnlyList<WorkingWindow> days, IReadOnlyList<CalendarEvent> calendar,
        IReadOnlyList<WeeklyWorkItem> work, WeeklyPlanOptions options, DateTimeOffset now)
    {
        var events = Relevant(calendar);
        var guardian = events.Where(e => e.IsNekomataManaged && e.End > now).ToList();
        var minimum = (int)options.MinimumBlock.TotalMinutes;

        // Work already in the calendar is not allocated again.
        var existingByTask = guardian.Select(e => (Task: TaskIdOf(e), Minutes: (int)(e.End - Max(e.Start, now)).TotalMinutes))
            .Where(x => x.Task is not null).GroupBy(x => x.Task!.Value).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));
        var existingTitles = guardian.Select(e => e.Subject.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unscheduled = new List<UnscheduledWork>();
        var items = new List<Item>();
        foreach (var (w, rank) in work.Select((w, i) => (w, i)))
        {
            var already = w.TaskId is { } t ? existingByTask.GetValueOrDefault(t) : w.IsFollowUp && existingTitles.Contains(w.Title.Trim()) ? w.RemainingMinutes : 0;
            var remaining = w.RemainingMinutes - already;
            if (w.RemainingMinutes <= 0) continue;
            if (remaining <= 0) { unscheduled.Add(new(w.Key, w.Title, 0, $"Already in your calendar ({Hours(already)} in focus blocks).")); continue; }
            items.Add(new Item(w, rank, remaining, already));
        }

        var blocks = new List<PlannedFocusBlock>();
        var capacity = new List<DayCapacity>();
        foreach (var day in days.OrderBy(d => d.Day))
        {
            var start = Snap(Max(day.Start, now));
            if (start >= day.End) { capacity.Add(new(day.Day, 0, 0, 0, 0, 0)); continue; }
            var lunch = day.LunchStart is { } ls && day.Lunch > TimeSpan.Zero ? (ls, ls + day.Lunch) : ((DateTimeOffset, DateTimeOffset)?)null;
            var working = Minutes(start, day.End) - (lunch is { } l ? Overlap(l.Item1, l.Item2, start, day.End) : 0);
            var dayEvents = events.Where(e => e.Start < day.End && e.End > start).ToList();
            var allDay = dayEvents.Any(e => e.IsAllDay);
            var meetingIntervals = Merge(dayEvents.Where(e => !e.IsNekomataManaged)
                .Select(e => e.IsAllDay ? (start, day.End) : (Max(e.Start, start), Min(e.End + options.MeetingBuffer, day.End))));
            var meetings = allDay ? working : meetingIntervals.Sum(i => Minutes(i.Item1, i.Item2) - (lunch is { } ll ? Overlap(ll.Item1, ll.Item2, i.Item1, i.Item2) : 0));
            var existing = dayEvents.Where(e => e.IsNekomataManaged && !e.IsAllDay).Sum(e => Overlap(e.Start, e.End, start, day.End));
            var available = Math.Max(0, working - meetings);
            var reactive = (int)Math.Round(available * Math.Clamp(options.ReactivePercent, 0, 90) / 100.0);
            var budget = Math.Max(0, available - reactive - existing);
            var planned = 0;

            var busy = meetingIntervals
                .Concat(dayEvents.Where(e => e.IsNekomataManaged && !e.IsAllDay).Select(e => (e.Start, e.End)))
                .Concat(lunch is { } x ? new[] { x } : Array.Empty<(DateTimeOffset, DateTimeOffset)>()).ToList();
            var free = allDay ? new List<(DateTimeOffset, DateTimeOffset)>() : Subtract(start, day.End, busy);
            var usedToday = new Dictionary<string, int>();
            PlannedFocusBlock? previous = null;

            foreach (var (slotStart, slotEnd) in free)
            {
                var cursor = Snap(slotStart);
                while (cursor < slotEnd && budget - planned > 0)
                {
                    if (options.AvoidHours.Contains(cursor.LocalDateTime.Hour) &&
                        !items.Any(i => i.Remaining > 0 && i.Work.IsFollowUp && Eligible(i, day.Day)))
                    {
                        cursor = new DateTimeOffset(cursor.Date.AddHours(cursor.Hour + 1), cursor.Offset);
                        continue;
                    }
                    var room = Math.Min(Minutes(cursor, slotEnd), budget - planned);
                    var eligible = items.Where(i => i.Remaining > 0 && Eligible(i, day.Day) &&
                                                    usedToday.GetValueOrDefault(i.Work.Key) < options.MaximumPerItemPerDay.TotalMinutes &&
                                                    (!options.AvoidHours.Contains(cursor.LocalDateTime.Hour) || i.Work.IsFollowUp))
                        .OrderBy(i => i.Rank).ToList();
                    var pick = Choose(eligible, previous, cursor, room, minimum, options, usedToday);
                    if (pick is null) break;
                    var (item, length) = pick.Value;
                    var block = new PlannedFocusBlock(item.Work.Key, item.Work.TaskId, item.Work.ProjectId, item.Work.Title,
                        cursor, cursor.AddMinutes(length), 0, 0, item.Work.Why);
                    blocks.Add(block);
                    item.Remaining -= length;
                    item.Planned += length;
                    usedToday[item.Work.Key] = usedToday.GetValueOrDefault(item.Work.Key) + length;
                    planned += length;
                    previous = block;
                    cursor = block.End;
                }
            }
            capacity.Add(new(day.Day, working, meetings, reactive, existing, planned));
        }

        // Number the parts of split work.
        var numbered = blocks.GroupBy(b => b.Key).SelectMany(g => g.OrderBy(b => b.Start).Select((b, i) => b with { Part = i + 1, Parts = g.Count() }))
            .OrderBy(b => b.Start).ToList();

        var lastDay = days.Count == 0 ? DateOnly.FromDateTime(now.LocalDateTime) : days.Max(d => d.Day);
        var reserve = Math.Clamp(options.ReactivePercent, 0, 90);
        foreach (var item in items.Where(i => i.Remaining > 0).OrderBy(i => i.Rank))
        {
            var risk = item.Work.DueAt is { } due && DateOnly.FromDateTime(due) <= lastDay ? $"At risk: due {due:ddd d MMM}. " : "";
            var reason = item.Work.EarliestDay is { } from && from > lastDay ? $"Can't start before {from:ddd d MMM}, after this week."
                : item.Planned > 0 ? $"Partly planned ({Hours(item.Planned)}); {Hours(item.Remaining)} doesn't fit this week after meetings and the {reserve}% reactive reserve."
                : $"No room this week after meetings, higher-ranked work and the {reserve}% reactive reserve.";
            unscheduled.Add(new(item.Work.Key, item.Work.Title, item.Remaining, risk + reason));
        }

        var priorities = items.Where(i => i.Planned > 0).OrderBy(i => i.Rank).Take(5).Select(i =>
        {
            var lastBlock = numbered.Where(b => b.Key == i.Work.Key).Max(b => b.End);
            var late = i.Work.DueAt is { } due && lastBlock.LocalDateTime > due ? $" Finishes after its due date ({due:ddd d MMM})." : "";
            return $"{i.Work.Title}: {Hours(i.Planned)}{(i.Existing > 0 ? $" plus {Hours(i.Existing)} already booked" : "")}. {i.Work.Why}".Trim() + late;
        }).ToList();

        return new(numbered, unscheduled, capacity, priorities, Fingerprint(numbered));
    }

    /// <summary>
    /// For a short-notice meeting: the Guardian focus blocks it would land on, each with the first later free slot of the
    /// same length this week (null when none). External meetings are never offered as movable.
    /// </summary>
    public static IReadOnlyList<MovableBlock> MovableFor(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<WorkingWindow> days,
        IReadOnlyList<CalendarEvent> calendar, WeeklyPlanOptions options, DateTimeOffset now)
    {
        var events = Relevant(calendar);
        var result = new List<MovableBlock>();
        var taken = new List<(DateTimeOffset, DateTimeOffset)> { (start, end) };
        foreach (var block in events.Where(e => e.IsNekomataManaged && !e.IsAllDay && e.Start < end && e.End > start).OrderBy(e => e.Start))
        {
            var length = block.End - block.Start;
            DateTimeOffset? moveTo = null;
            var meetingDay = DateOnly.FromDateTime(start.LocalDateTime);
            foreach (var day in days.Where(d => d.Day >= meetingDay).OrderBy(d => d.Day))
            {
                var from = Snap(Max(Max(day.Start, now), day.Day == meetingDay ? end : day.Start));
                var busy = events.Where(e => e.Id != block.Id && e.Start < day.End && e.End > from)
                    .Select(e => e.IsAllDay ? (day.Start, day.End) : (e.Start, e.IsNekomataManaged ? e.End : e.End + options.MeetingBuffer))
                    .Concat(taken)
                    .Concat(day.LunchStart is { } ls && day.Lunch > TimeSpan.Zero ? new[] { (ls, ls + day.Lunch) } : Array.Empty<(DateTimeOffset, DateTimeOffset)>());
                var slots = Subtract(from, day.End, busy.ToList()).Where(s => s.Item2 - Snap(s.Item1) >= length).ToList();
                if (slots.Count > 0) { moveTo = Snap(slots[0].Item1); taken.Add((moveTo.Value, moveTo.Value + length)); break; }
            }
            result.Add(new(block.Subject, block.Start, block.End, moveTo));
        }
        return result;
    }

    /// <summary>The highest-ranked item that fits here, preferring to continue the task or project just before it.</summary>
    private static (Item Item, int Length)? Choose(List<Item> eligible, PlannedFocusBlock? previous, DateTimeOffset cursor, int room,
        int minimum, WeeklyPlanOptions options, Dictionary<string, int> usedToday)
    {
        IEnumerable<Item> order = eligible;
        if (previous is not null && previous.End == cursor)
        {
            var near = eligible.Take(ContinuityWindow).ToList();
            var same = near.FirstOrDefault(i => i.Work.Key == previous.Key) ??
                       near.FirstOrDefault(i => previous.ProjectId is not null && i.Work.ProjectId == previous.ProjectId);
            if (same is not null) order = new[] { same }.Concat(eligible.Where(i => i != same));
        }
        foreach (var item in order)
        {
            var perDay = (int)options.MaximumPerItemPerDay.TotalMinutes - usedToday.GetValueOrDefault(item.Work.Key);
            var length = Chunk(item.Remaining, minimum, (int)options.MaximumBlock.TotalMinutes, Math.Min(room, perDay));
            if (length > 0) return (item, length);
        }
        return null;
    }

    /// <summary>How much of the remaining effort to place in a gap: whole when small, otherwise up to the maximum block,
    /// never a fragment below the minimum unless the work itself is that small.</summary>
    public static int Chunk(int remaining, int minimum, int maximum, int room)
    {
        var target = remaining <= maximum ? remaining : remaining - maximum < minimum ? remaining - minimum : maximum;
        var length = Math.Min(target, room);
        if (length < Math.Min(minimum, remaining)) return 0;
        // Leave nothing smaller than the minimum behind when it can be avoided.
        var left = remaining - length;
        if (left > 0 && left < minimum && length - (minimum - left) >= minimum) length -= minimum - left;
        return length;
    }

    private static bool Eligible(Item item, DateOnly day) => item.Work.EarliestDay is not { } from || from <= day;

    private static List<CalendarEvent> Relevant(IReadOnlyList<CalendarEvent> calendar) => calendar
        .Where(e => !e.IsCancelled && !e.ResponseStatus.Equals("declined", StringComparison.OrdinalIgnoreCase) &&
                    !e.ShowAs.Equals("free", StringComparison.OrdinalIgnoreCase))
        .ToList();

    internal static long? TaskIdOf(CalendarEvent e)
    {
        var m = TaskMarker().Match(e.BodyPreview ?? "");
        return m.Success && long.TryParse(m.Groups["id"].Value, out var id) ? id : null;
    }

    private static List<(DateTimeOffset, DateTimeOffset)> Merge(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> intervals)
    {
        var merged = new List<(DateTimeOffset, DateTimeOffset)>();
        foreach (var (s, e) in intervals.Where(i => i.End > i.Start).OrderBy(i => i.Start))
            if (merged.Count > 0 && s <= merged[^1].Item2) merged[^1] = (merged[^1].Item1, Max(merged[^1].Item2, e));
            else merged.Add((s, e));
        return merged;
    }

    private static List<(DateTimeOffset, DateTimeOffset)> Subtract(DateTimeOffset start, DateTimeOffset end, List<(DateTimeOffset, DateTimeOffset)> busy)
    {
        var free = new List<(DateTimeOffset, DateTimeOffset)>();
        var cursor = start;
        foreach (var (s, e) in Merge(busy).Where(b => b.Item2 > start && b.Item1 < end))
        {
            if (s > cursor) free.Add((cursor, Min(s, end)));
            cursor = Max(cursor, e);
        }
        if (cursor < end) free.Add((cursor, end));
        return free.Where(f => f.Item2 - f.Item1 >= TimeSpan.FromMinutes(10)).ToList();
    }

    private static string Fingerprint(IEnumerable<PlannedFocusBlock> blocks) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", blocks.Select(b => $"{b.Key}|{b.Start:O}|{b.End:O}")))))[..16];

    private static DateTimeOffset Snap(DateTimeOffset t)
    {
        var extra = t.Minute % 5 == 0 && t.Second == 0 && t.Millisecond == 0 ? 0 : 5 - t.Minute % 5;
        return new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Offset).AddMinutes(extra);
    }

    private static int Minutes(DateTimeOffset a, DateTimeOffset b) => Math.Max(0, (int)(b - a).TotalMinutes);
    private static int Overlap(DateTimeOffset s1, DateTimeOffset e1, DateTimeOffset s2, DateTimeOffset e2) => Minutes(Max(s1, s2), Min(e1, e2));
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    internal static string Hours(int minutes) => minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60}h" : $"{minutes / 60}h {minutes % 60:00}m";

    [GeneratedRegex(@"NEKOMATA:(?:TASK:)?(?<id>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex TaskMarker();

    private sealed class Item(WeeklyWorkItem work, int rank, int remaining, int existing)
    {
        public WeeklyWorkItem Work { get; } = work;
        public int Rank { get; } = rank;
        public int Remaining { get; set; } = remaining;
        public int Existing { get; } = existing;
        public int Planned { get; set; }
    }
}
