namespace Nekomata.Core.Guardian;

/// <summary>
/// "Where were we?" - the thread the user was on before he got pulled away: the focus session running or the last one
/// he finished or put on hold, the last thing he asked Guardian (and the gist of the answer), and what's on now and
/// next. Read-only; the catch-up of what came in meanwhile is added after these lines.
/// </summary>
public static class WhereWereWe
{
    public sealed record LastMission(string Title, string Outcome, DateTime At, int? MinutesLeft = null);

    public sealed record Inputs(
        string? ActiveMission = null,
        TimeSpan ActiveElapsed = default,
        bool ActivePaused = false,
        LastMission? Last = null,
        string? LastAsked = null,
        DateTime? LastAskedAt = null,
        string? LastAnswer = null,
        string? NowTitle = null,
        string? NowKind = null,
        string? NextTime = null,
        string? NextTitle = null);

    public static IReadOnlyList<string> Lines(Inputs i)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(i.ActiveMission))
        {
            var mins = Math.Max(1, (int)Math.Round(i.ActiveElapsed.TotalMinutes));
            lines.Add($"You're on {i.ActiveMission.Trim()}, {mins} min in{(i.ActivePaused ? " (paused)" : "")}.");
        }
        else if (i.Last is { } last && !string.IsNullOrWhiteSpace(last.Title))
        {
            lines.Add(last.Outcome.Equals("Deferred", StringComparison.OrdinalIgnoreCase)
                ? $"You put {last.Title.Trim()} on hold at {last.At:HH:mm}" +
                  (last.MinutesLeft is > 0 ? $", with about {last.MinutesLeft} min left." : ".")
                : $"You finished {last.Title.Trim()} at {last.At:HH:mm}.");
        }

        if (!string.IsNullOrWhiteSpace(i.LastAsked))
        {
            var line = $"{(i.LastAskedAt is { } at ? $"At {at:HH:mm} y" : "Y")}ou asked me: \"{Trim(OneLine(i.LastAsked), 100)}\"";
            var gist = Gist(i.LastAnswer);
            lines.Add(gist.Length > 0 ? $"{line}. I said: {gist}" : $"{line}.");
        }

        if (string.IsNullOrWhiteSpace(i.ActiveMission) && !string.IsNullOrWhiteSpace(i.NowTitle))
            lines.Add($"Now: {i.NowTitle.Trim()}{(string.IsNullOrWhiteSpace(i.NowKind) ? "" : $" ({i.NowKind.Trim().ToLowerInvariant()})")}.");
        if (!string.IsNullOrWhiteSpace(i.NextTitle))
            lines.Add($"Next: {(string.IsNullOrWhiteSpace(i.NextTime) ? "" : i.NextTime!.Trim() + " ")}{i.NextTitle.Trim()}.");
        return lines;
    }

    /// <summary>The mission title from a Chronicle narrative ("X completed in 40m…", "X deferred after 20 minutes; 25 predicted minutes remain.").</summary>
    public static LastMission? FromNarrative(string narrative, string outcome, DateTime at)
    {
        if (string.IsNullOrWhiteSpace(narrative)) return null;
        foreach (var marker in new[] { " completed in ", " deferred after " })
        {
            var cut = narrative.IndexOf(marker, StringComparison.Ordinal);
            if (cut <= 0) continue;
            int? left = null;
            var remain = System.Text.RegularExpressions.Regex.Match(narrative, @"(\d+) predicted minutes remain");
            if (remain.Success && int.TryParse(remain.Groups[1].Value, out var n)) left = n;
            return new(narrative[..cut].Trim(), outcome, at, left);
        }
        return null;
    }

    private static string Gist(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return "";
        var first = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Length > 0 && !l.All(c => char.IsUpper(c) || !char.IsLetter(c))) ?? "";
        first = first.TrimStart('•', '-', ' ');
        var stop = first.IndexOfAny(new[] { '.', '!', '?' });
        if (stop > 20) first = first[..(stop + 1)];
        return Trim(first, 140);
    }

    private static string OneLine(string s) => string.Join(' ', s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
}
