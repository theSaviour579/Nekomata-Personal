namespace Nekomata.Core.Guardian.Learning;

/// <summary>
/// Workflow discovery: noticing that the user does the same few things in the same order on several days, and offering
/// to make them a protocol. Deliberately simple and explainable: a run of 3–5 commands, each within 15 minutes of the
/// last, seen in that exact order on 3 or more different days in the last three weeks, not already a protocol and not
/// recently turned down. Only replayable commands are ever recorded (opening apps, reports, briefs), never notes,
/// replies or anything with content in it. Suggestions are made on a decision card; nothing is created silently.
/// Pure, so it's tested.
/// </summary>
public static class WorkflowDiscovery
{
    public sealed record Step(DateTimeOffset At, string Command);
    public sealed record Suggestion(IReadOnlyList<string> Steps, IReadOnlyList<DateTime> Days, string Name)
    {
        public string Key => string.Join(" ; ", Steps);
        public string Why => $"You did these in this order on {Days.Count} days ({string.Join(", ", Days.Select(d => d.ToString("ddd d MMM")))}).";
    }

    public const int MinDays = 3, MinLength = 3, MaxLength = 5;
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(21);

    public static Suggestion? Suggest(IReadOnlyList<Step> history, DateTimeOffset now, IEnumerable<IReadOnlyList<string>> existingProtocols,
        IEnumerable<string> declinedKeys)
    {
        var declined = new HashSet<string>(declinedKeys, StringComparer.OrdinalIgnoreCase);
        var existing = existingProtocols.Select(p => string.Join(" ; ", p.Select(Normalise))).ToList();
        var days = history.Where(s => s.At >= now - LookBack && s.At <= now)
            .OrderBy(s => s.At)
            .GroupBy(s => s.At.LocalDateTime.Date);

        // Every qualifying run on every day, counted once per day.
        var seen = new Dictionary<string, (List<string> Steps, HashSet<DateTime> Days, double Hour)>(StringComparer.OrdinalIgnoreCase);
        foreach (var day in days)
        {
            var steps = day.ToList();
            var dayRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < steps.Count; i++)
                for (var length = MinLength; length <= MaxLength && i + length <= steps.Count; length++)
                {
                    var run = steps.Skip(i).Take(length).ToList();
                    if (run.Zip(run.Skip(1)).Any(p => p.Second.At - p.First.At > MaxGap)) break;
                    var commands = run.Select(r => Normalise(r.Command)).ToList();
                    if (commands.Distinct().Count() < commands.Count) continue;          // repeats aren't a routine
                    var key = string.Join(" ; ", commands);
                    if (!dayRuns.Add(key)) continue;
                    if (!seen.TryGetValue(key, out var entry)) seen[key] = entry = (commands, new HashSet<DateTime>(), run[0].At.LocalDateTime.TimeOfDay.TotalHours);
                    entry.Days.Add(day.Key);
                }
        }

        var best = seen.Values
            .Where(v => v.Days.Count >= MinDays)
            .Where(v => !declined.Contains(string.Join(" ; ", v.Steps)))
            .Where(v => !existing.Any(p => p.Contains(string.Join(" ; ", v.Steps), StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(v => v.Steps.Count).ThenByDescending(v => v.Days.Count)
            .FirstOrDefault();
        if (best.Steps is null) return null;
        // A longer run already covers its shorter pieces, so only the longest is offered.
        return new Suggestion(best.Steps, best.Days.OrderBy(d => d).ToList(), NameFor(best.Hour));
    }

    public static string NameFor(double hour) => hour < 10.5 ? "my start" : hour >= 16 ? "my wind down" : "my routine";

    public static string Normalise(string command) =>
        string.Join(' ', command.Trim().TrimEnd('.', '!', '?').ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
