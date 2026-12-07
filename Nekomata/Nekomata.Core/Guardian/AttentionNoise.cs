using System.Text.Json;
using Nekomata.Models.Guardian;

namespace Nekomata.Core.Guardian;

/// <summary>
/// Which kinds of Needs-you item the user actually uses. Built from the Chronicle: AttentionRequired (raised; from 30 Oct
/// its metadata says whether it was shown), InterruptionReleased (a held item shown later), AttentionOpened and
/// dismissals. A source he's been shown plenty of and never opened is quietened: its routine items go to the briefing
/// instead of Needs you. Critical and high items are never quietened, and "that was important" on one brings it back.
/// </summary>
public static class AttentionNoise
{
    public const int QuietAfterShown = 8;
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);

    public sealed record SourceStat(string Source, int Raised, int Shown, int Opened, int Dismissed);

    public static IReadOnlyList<SourceStat> BySource(IEnumerable<WorkdayEvent> events)
    {
        var list = events.ToList();
        bool Is(WorkdayEvent e, string type) => e.EventType.Equals(type, StringComparison.OrdinalIgnoreCase);
        return list.Where(e => Is(e, "AttentionRequired") || Is(e, "AttentionOpened") || Is(e, "InterruptionReleased"))
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Category) ? "Other" : e.Category.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new SourceStat(g.Key,
                g.Count(e => Is(e, "AttentionRequired")),
                g.Count(e => Is(e, "AttentionRequired") && WasShown(e)) + g.Count(e => Is(e, "InterruptionReleased")),
                g.Count(e => Is(e, "AttentionOpened")),
                list.Count(e => Is(e, "AttentionResolved") && e.Outcome.Equals("Dismissed", StringComparison.OrdinalIgnoreCase) &&
                                e.Category.Equals(g.Key, StringComparison.OrdinalIgnoreCase))))
            .Where(s => s.Raised + s.Shown > 0)
            .OrderByDescending(s => s.Raised).ThenBy(s => s.Source)
            .ToList();
    }

    /// <summary>Sources shown at least <see cref="QuietAfterShown"/> times in the window and never opened.</summary>
    public static IReadOnlySet<string> QuietSources(IEnumerable<WorkdayEvent> events, DateTimeOffset now, IEnumerable<string>? keepLoud = null)
    {
        var keep = new HashSet<string>(keepLoud ?? [], StringComparer.OrdinalIgnoreCase);
        var recent = events.Where(e => e.OccurredAt >= now - Window && e.OccurredAt <= now);
        return BySource(recent)
            .Where(s => s.Shown >= QuietAfterShown && s.Opened == 0 && !keep.Contains(s.Source) && !NeverQuiet(s.Source))
            .Select(s => s.Source)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool HasShownData(IEnumerable<WorkdayEvent> events) =>
        events.Any(e => e.EventType.Equals("AttentionRequired", StringComparison.OrdinalIgnoreCase) && ShownFlag(e) is not null);

    /// <summary>Guardian's own health checks always show: they're about Guardian itself not working.</summary>
    public static bool NeverQuiet(string source) => source.Equals("Guardian", StringComparison.OrdinalIgnoreCase);

    private static bool WasShown(WorkdayEvent e) => ShownFlag(e) ?? false;

    private static bool? ShownFlag(WorkdayEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.Metadata) || !e.Metadata.Contains("Shown", StringComparison.Ordinal)) return null;
        try
        {
            using var json = JsonDocument.Parse(e.Metadata);
            return json.RootElement.TryGetProperty("Shown", out var shown) && shown.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? shown.GetBoolean() : null;
        }
        catch (JsonException) { return null; }
    }
}
