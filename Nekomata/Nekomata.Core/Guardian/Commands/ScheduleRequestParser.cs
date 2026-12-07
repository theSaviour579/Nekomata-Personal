using System.Globalization;
using System.Text.RegularExpressions;

namespace Nekomata.Core.Guardian.Commands;

/// <summary>"schedule the budget review for Friday": an existing task or project (<see cref="Kind"/> when named) and the day asked for.
/// An empty <see cref="Target"/> means the item was not named ("schedule it for Friday").</summary>
public sealed record ScheduleRequest(string Target, GuardianEntityType? Kind, string DayPhrase, string? TimeOfDay);

/// <summary>What to do with a scheduling request: schedule <see cref="Entity"/> on <see cref="Day"/>, or ask <see cref="Question"/>.</summary>
public sealed record ScheduleDecision(GuardianEntity? Entity, DateOnly? Day, string? Question)
{
    public bool CanSchedule => Question is null && Entity is not null && Day is not null;
}

/// <summary>
/// Recognises a request to schedule an existing task or project on a named day, ahead of every other command, so the
/// day is never lost and the words in a task name ("report", "backup", "security") cannot send it to another engine.
/// Requests for something new (a meeting, a new task, a change) and requests about a whole day are left to their own commands.
/// </summary>
public static partial class ScheduleRequestParser
{
    private static readonly HashSet<string> Vague = new(StringComparer.OrdinalIgnoreCase)
    {
        "it", "this", "that", "them", "these", "those", "something", "stuff", "things", "everything", "work", "some work",
        "a task", "a project", "the task", "the project", "my task", "my tasks", "my project", "my projects", "a job", "one",
    };

    public static ScheduleRequest? Parse(string? input)
    {
        var text = (input ?? "").Trim().TrimEnd('.', '!', '?').Replace('’', '\'');
        var m = RequestRegex().Match(text);
        if (!m.Success) return null;
        var target = m.Groups["t"].Value.Trim();
        if (NotAnExistingItemRegex().IsMatch(target)) return null;
        target = TimeForRegex().Replace(target, "");
        GuardianEntityType? kind = null;
        var prefix = KindPrefixRegex().Match(target);
        if (prefix.Success)
        {
            kind = prefix.Groups["k"].Value.Equals("project", StringComparison.OrdinalIgnoreCase) ? GuardianEntityType.Project : GuardianEntityType.Task;
            target = target[prefix.Length..].Trim();
        }
        var suffix = KindSuffixRegex().Match(target);
        if (suffix.Success && !Vague.Contains(target))
        {
            kind ??= suffix.Groups["k"].Value.Equals("project", StringComparison.OrdinalIgnoreCase) ? GuardianEntityType.Project : GuardianEntityType.Task;
            target = target[..suffix.Index].Trim();
        }
        target = target.Trim('"', '\'', ' ');
        if (!Vague.Contains(target)) target = LeadingArticleRegex().Replace(target, "");
        if (Vague.Contains(target) || Vague.Contains(m.Groups["t"].Value.Trim())) target = "";
        var time = m.Groups["p"].Success ? m.Groups["p"].Value.ToLowerInvariant()
            : m.Groups["at"].Success ? "at " + m.Groups["at"].Value.ToLowerInvariant() : null;
        return new(target, kind, m.Groups["d"].Value.Trim(), time);
    }

    /// <summary>
    /// Settles a request against the resolved item. Anything not certain (no item named, an unknown or tied name, a person,
    /// or a day that is not one calendar date) becomes a question back, never a guess and never a different action.
    /// </summary>
    public static ScheduleDecision Decide(ScheduleRequest request, DateTime today, GuardianEntityResolution? resolution)
    {
        var day = ResolveDay(request.DayPhrase, today);
        var when = day is { } d ? d.ToString("dddd d MMMM", CultureInfo.GetCultureInfo("en-GB")) : request.DayPhrase;
        if (request.Target.Length == 0)
            return new(null, day, $"Which task or project would you like scheduled for {when}, Sir?");
        var entity = resolution?.Entity;
        var usable = resolution is { IsResolved: true } && entity!.Type is GuardianEntityType.Task or GuardianEntityType.Project
                     && (request.Kind is null || entity.Type == request.Kind);
        if (!usable)
        {
            var options = (resolution?.Alternatives ?? [])
                .Where(x => x.Type is GuardianEntityType.Task or GuardianEntityType.Project)
                .Select(x => $"{x.Name} ({(x.Type == GuardianEntityType.Project ? "project" : "task")})")
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList();
            var noun = request.Kind == GuardianEntityType.Project ? "project" : request.Kind == GuardianEntityType.Task ? "task" : "task or project";
            return new(null, day, options.Count > 0
                ? $"Which {noun} did you mean for \"{request.Target}\", Sir: {string.Join(", ", options)}?"
                : $"I can't find a {noun} called \"{request.Target}\", Sir. Which one should I schedule for {when}?");
        }
        if (day is null)
            return new(entity, null, $"Which day would you like {entity!.Name} scheduled for, Sir?");
        // The actionability gate applies to requests too: a waiting, blocked or dependent task is explained, not scheduled.
        if (entity!.Value is Nekomata.Models.Tasks.NekomataTask task &&
            Nekomata.Core.Workspace.TaskActionability.Assess(task, day.Value.ToDateTime(new TimeOnly(9, 0))) is { Actionable: false } gate)
            return new(entity, day, $"{task.Title} can't be scheduled for {when}, Sir. {gate.Reason} Next: {gate.NextStep}");
        return new(entity, day, null);
    }

    /// <summary>The calendar date a day phrase names, seen from <paramref name="today"/>; null when it names no single future day.</summary>
    public static DateOnly? ResolveDay(string? phrase, DateTime today)
    {
        var p = (phrase ?? "").Trim().ToLowerInvariant();
        if (p.StartsWith("on ")) p = p[3..];
        var day = DateOnly.FromDateTime(today);
        switch (p)
        {
            case "today": return day;
            case "tomorrow": return day.AddDays(1);
            case "the day after tomorrow" or "day after tomorrow": return day.AddDays(2);
        }
        var weekday = WeekdayRegex().Match(p);
        if (weekday.Success)
        {
            var target = ParseWeekday(weekday.Groups["w"].Value);
            var ahead = ((int)target - (int)day.DayOfWeek + 7) % 7;
            return weekday.Groups["q"].Value switch
            {
                "this" => day.AddDays(ahead),
                // "next Friday" is the Friday of next week (weeks start on Monday).
                "next" => day.AddDays(7 - ((int)day.DayOfWeek + 6) % 7 + ((int)target + 6) % 7),
                _ => day.AddDays(ahead == 0 ? 7 : ahead),
            };
        }
        var numeric = NumericDateRegex().Match(p);
        if (numeric.Success)
        {
            var year = numeric.Groups["y"].Success ? int.Parse(numeric.Groups["y"].Value, CultureInfo.InvariantCulture) : day.Year;
            if (year < 100) year += 2000;
            return Build(year, int.Parse(numeric.Groups["m"].Value, CultureInfo.InvariantCulture),
                int.Parse(numeric.Groups["d"].Value, CultureInfo.InvariantCulture), day, !numeric.Groups["y"].Success);
        }
        var iso = IsoDateRegex().Match(p);
        if (iso.Success)
            return Build(int.Parse(iso.Groups["y"].Value, CultureInfo.InvariantCulture), int.Parse(iso.Groups["m"].Value, CultureInfo.InvariantCulture),
                int.Parse(iso.Groups["d"].Value, CultureInfo.InvariantCulture), day, rollYear: false);
        var named = NamedDateRegex().Match(p);
        if (named.Success)
        {
            var n = int.Parse(named.Groups["d1"].Success ? named.Groups["d1"].Value : named.Groups["d2"].Value, CultureInfo.InvariantCulture);
            if (!named.Groups["mo"].Success)
            {
                // "the 12th": this month, or next month once this month's has passed.
                var candidate = Build(day.Year, day.Month, n, day, rollYear: false);
                if (candidate is not null) return candidate;
                var next = day.AddMonths(1);
                return Build(next.Year, next.Month, n, day, rollYear: false);
            }
            var month = ParseMonth(named.Groups["mo"].Value);
            var hasYear = named.Groups["y"].Success;
            return Build(hasYear ? int.Parse(named.Groups["y"].Value, CultureInfo.InvariantCulture) : day.Year, month, n, day, !hasYear);
        }
        return null;
    }

    private static DateOnly? Build(int year, int month, int dayOfMonth, DateOnly today, bool rollYear)
    {
        if (month is < 1 or > 12 || dayOfMonth < 1 || dayOfMonth > DateTime.DaysInMonth(year, month)) return null;
        var date = new DateOnly(year, month, dayOfMonth);
        if (date >= today) return date;
        if (!rollYear) return null;
        return dayOfMonth <= DateTime.DaysInMonth(year + 1, month) ? new DateOnly(year + 1, month, dayOfMonth) : null;
    }

    private static DayOfWeek ParseWeekday(string w) => w[..3] switch
    {
        "mon" => DayOfWeek.Monday, "tue" => DayOfWeek.Tuesday, "wed" => DayOfWeek.Wednesday, "thu" => DayOfWeek.Thursday,
        "fri" => DayOfWeek.Friday, "sat" => DayOfWeek.Saturday, _ => DayOfWeek.Sunday,
    };

    private static int ParseMonth(string m) => Array.IndexOf(
        ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"], m[..3].ToLowerInvariant()) + 1;

    private const string Weekdays = @"monday|tuesday|wednesday|thursday|friday|saturday|sunday|mon|tues?|wed|thur?s?|fri|sat|sun";
    private const string Months = @"january|february|march|april|may|june|july|august|september|october|november|december|jan|feb|mar|apr|jun|jul|aug|sept?|oct|nov|dec";
    private const string Day = @"today|tomorrow|(?:the\s+)?day\s+after\s+tomorrow|(?:(?:this|next)\s+)?(?:" + Weekdays + @")|(?:the\s+)?\d{1,2}(?:st|nd|rd|th)?(?:\s+(?:of\s+)?(?:" + Months + @")(?:\s+\d{4})?)?|(?:" + Months + @")\s+\d{1,2}(?:st|nd|rd|th)?(?:,?\s+\d{4})?|\d{1,2}/\d{1,2}(?:/\d{2,4})?|\d{4}-\d{2}-\d{2}|next\s+week|this\s+week|later|soon|sometime|some\s+time|next\s+month";

    [GeneratedRegex(@"^(?:(?:please|can\s+you|could\s+you|would\s+you|will\s+you|i\s+(?:want|need|would\s+like)\s+to|i'd\s+like\s+to|let's|guardian,?)\s+)*(?:schedule|reschedule|plan|slot)\s+(?:in\s+)?(?<t>.+?)\s+(?:in\s+)?(?:for|on|to|into)\s+(?<d>" + Day + @")(?:\s+(?:(?:in\s+the\s+)?(?<p>morning|afternoon|evening)|at\s+(?<at>\d{1,2}(?::\d{2})?\s*(?:am|pm)?)))?(?:,?\s+please)?$", RegexOptions.IgnoreCase)]
    private static partial Regex RequestRegex();

    // A new meeting, call, change or task, or a whole day, belongs to its own command; this one moves existing work.
    [GeneratedRegex(@"^(?:(?:a|an|another)\s+(?!task$|project$|job$)|new\s|to\s|meeting|call\b|time\s+with|(?:the\s+)?(?:planned\s+)?change\b|(?:my|the)\s+(?:day|week|morning|afternoon)$|tomorrow$|today$|leave\b|holiday\b|annual\s+leave)", RegexOptions.IgnoreCase)]
    private static partial Regex NotAnExistingItemRegex();

    [GeneratedRegex(@"^(?:(?:the|my|our)\s+)?(?<k>task|project)\s*[:\-]?\s+", RegexOptions.IgnoreCase)]
    private static partial Regex KindPrefixRegex();

    [GeneratedRegex(@"^(?:time\s+(?:for|to\s+work\s+on|to\s+do)\s+|work\s+on\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex TimeForRegex();

    [GeneratedRegex(@"^(?:the|my|our)\s+(?=\S)", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingArticleRegex();

    [GeneratedRegex(@"\s+(?<k>task|project)$", RegexOptions.IgnoreCase)]
    private static partial Regex KindSuffixRegex();

    [GeneratedRegex(@"^(?:(?<q>this|next)\s+)?(?<w>" + Weekdays + @")$", RegexOptions.IgnoreCase)]
    private static partial Regex WeekdayRegex();

    [GeneratedRegex(@"^(?<d>\d{1,2})/(?<m>\d{1,2})(?:/(?<y>\d{2,4}))?$")]
    private static partial Regex NumericDateRegex();

    [GeneratedRegex(@"^(?<y>\d{4})-(?<m>\d{2})-(?<d>\d{2})$")]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"^(?:(?:the\s+)?(?<d1>\d{1,2})(?:st|nd|rd|th)?(?:\s+(?:of\s+)?(?<mo>" + Months + @")(?:\s+(?<y>\d{4}))?)?|(?<mo>" + Months + @")\s+(?<d2>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<y>\d{4}))?)$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedDateRegex();
}
