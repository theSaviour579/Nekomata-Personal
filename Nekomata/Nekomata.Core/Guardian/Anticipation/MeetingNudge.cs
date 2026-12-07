using Nekomata.Integrations.MicrosoftGraph.Models;

namespace Nekomata.Core.Guardian.Anticipation;

/// <summary>
/// "You're due in…": a silent on-screen card about two minutes before a meeting with people, and once more if an online
/// meeting started a couple of minutes ago and the user isn't on a call. Never for Guardian's own blocks, all-day, cancelled
/// or declined meetings, and never while he's on a call. Pure, so it's tested.
/// </summary>
public static class MeetingNudge
{
    public enum Kind { Soon, Late }

    public sealed record Nudge(Kind Kind, CalendarEvent Meeting, string Key);

    public static readonly TimeSpan SoonLead = TimeSpan.FromSeconds(150);
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan LateUntil = TimeSpan.FromMinutes(10);

    public static bool IsMeeting(CalendarEvent e) =>
        !e.IsAllDay && !e.IsNekomataManaged && !e.IsCancelled && e.Attendees.Count > 0 && e.End > e.Start &&
        !e.ResponseStatus.Equals("declined", StringComparison.OrdinalIgnoreCase) &&
        !e.ShowAs.Equals("free", StringComparison.OrdinalIgnoreCase);

    public static Nudge? Next(IEnumerable<CalendarEvent> events, DateTimeOffset now, IReadOnlySet<string> alreadyShown,
        bool onCall, bool awayAtLocation)
    {
        if (onCall) return null;
        var meetings = events.Where(IsMeeting).OrderBy(e => e.Start).ToList();

        var soon = meetings.FirstOrDefault(e => e.Start > now && e.Start - now <= SoonLead && !alreadyShown.Contains(Key(e, Kind.Soon)));
        if (soon is not null) return new(Kind.Soon, soon, Key(soon, Kind.Soon));

        // Late only makes sense for an online meeting: "not on a call" says nothing about whether he's in a room.
        if (awayAtLocation) return null;
        var late = meetings.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.OnlineMeetingUrl) &&
                                                now - e.Start >= LateAfter && now - e.Start <= LateUntil && e.End > now &&
                                                !alreadyShown.Contains(Key(e, Kind.Late)));
        return late is null ? null : new(Kind.Late, late, Key(late, Kind.Late));
    }

    public static string Key(CalendarEvent e, Kind kind) => $"{kind}:{e.Id}:{e.Start.UtcDateTime:O}";

    public static string Headline(Nudge n, DateTimeOffset now, string title)
    {
        if (n.Kind == Kind.Late)
        {
            var ago = Math.Max(1, (int)Math.Round((now - n.Meeting.Start).TotalMinutes));
            return $"{title} started {ago} min ago";
        }
        var mins = Math.Max(1, (int)Math.Ceiling((n.Meeting.Start - now).TotalMinutes));
        return $"{title} in {mins} min";
    }
}
