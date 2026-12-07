using System.Text;
using System.Text.RegularExpressions;
using Nekomata.Core.Guardian.Commands;

namespace Nekomata.Core.Guardian.Context;

public enum SubjectKind { Screen, Ticket, Mission, Task, Project, HistoryQuery, Document, Attention }

/// <summary>
/// Something you and Guardian were just dealing with: what "this" or "it" refers to next. Never holds raw window or
/// mail text: <see cref="Summary"/> is a short description (capped) and <see cref="Keywords"/> are scrubbed of
/// addresses, phone and account numbers, so nothing private travels further than the feature that produced it.
/// </summary>
public sealed record Subject(SubjectKind Kind, string Key, string Label, string Summary, IReadOnlyList<string> Keywords,
    DateTimeOffset At, string Source, string WindowTitle = "", int? TicketId = null, long? TaskId = null)
{
    public const int MaxSummary = 240;

    public static Subject Create(SubjectKind kind, string key, string label, string summary, DateTimeOffset at, string source,
        string windowTitle = "", int? ticketId = null, long? taskId = null) =>
        new(kind, key, Trim(label, 120), Trim(summary, MaxSummary), ContextThread.Keywords($"{label} {summary}"), at, source,
            Trim(windowTitle, 200), ticketId, taskId);

    /// <summary>"what you were looking at in Outlook", …</summary>
    public string Describe() => Kind switch
    {
        SubjectKind.Ticket => $"#{TicketId} ({Label})",
        SubjectKind.Screen => $"what you were looking at ({Label})",
        SubjectKind.HistoryQuery => $"your question \"{Label}\"",
        SubjectKind.Document => $"the document {Label}",
        _ => Label
    };

    private static string Trim(string s, int max)
    {
        s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
    }
}

/// <summary>What "this" turned out to mean, or the question to ask when it can't be told.</summary>
public sealed record Resolution(Subject? Subject, string? Question)
{
    public bool Resolved => Subject is not null;
}

/// <summary>
/// The context thread: the last few subjects (newest first, 20 minutes each), so follow-ups like "have we had this
/// before?", "get everything ready to investigate it" and "actually, I'll do it tomorrow" mean the same thing they
/// meant a moment ago. It extends the single "last surfaced entity" (which "why?" still uses) rather than replacing it.
/// The rule throughout: never guess. Nothing recent, a noun that doesn't match ("this ticket" when the subject is a
/// document), or a different window in front now - and Guardian asks instead.
/// </summary>
public sealed class ContextThread
{
    public static readonly TimeSpan Life = TimeSpan.FromMinutes(20);
    private const int Capacity = 6;
    private readonly List<Subject> _subjects = [];

    public IReadOnlyList<Subject> Recent(DateTimeOffset now) => _subjects.Where(s => now - s.At <= Life).ToList();

    public void Push(Subject subject)
    {
        _subjects.RemoveAll(s => s.Key.Equals(subject.Key, StringComparison.OrdinalIgnoreCase));
        _subjects.Insert(0, subject);
        if (_subjects.Count > Capacity) _subjects.RemoveRange(Capacity, _subjects.Count - Capacity);
    }

    public void Clear() => _subjects.Clear();

    public Subject? Current(DateTimeOffset now) => Recent(now).FirstOrDefault();

    /// <param name="text">What you said ("have we had this ticket before?").</param>
    /// <param name="windowNow">The title of the window you're in now (other than Nekomata), if known.</param>
    /// <param name="windowChangedAt">When you last moved to a different window.</param>
    public Resolution Resolve(string text, DateTimeOffset now, string? windowNow = null, DateTimeOffset? windowChangedAt = null)
    {
        var recent = Recent(now);
        if (recent.Count == 0)
            return new(null, "I'm not sure what you mean by that: we haven't looked at anything in the last 20 minutes. Tell me what it is, or ask about what's on your screen.");

        // A noun narrows it: "this ticket", "this document", "this error", "this task".
        var wanted = NounKinds(text);
        var pool = wanted.Count == 0 ? recent : recent.Where(s => wanted.Contains(s.Kind)).ToList();
        if (pool.Count == 0)
            return new(null, $"I don't have a recent {NounWord(text)} in mind. The last thing we looked at was {recent[0].Describe()}; is that the one?");

        var pick = pool[0];
        // Two different things in the last couple of minutes and nothing to choose between them: ask.
        if (wanted.Count == 0 && pool.Count > 1 && pool[1].Kind != pick.Kind && pick.At - pool[1].At < TimeSpan.FromSeconds(90) &&
            !(pick.Kind == SubjectKind.HistoryQuery))
            return new(null, $"Do you mean {pick.Describe()} or {pool[1].Describe()}?");

        // "This" about the screen, but you've moved to another window since: check rather than answer about the wrong one.
        if (pick.Kind == SubjectKind.Screen && !string.IsNullOrWhiteSpace(windowNow) && windowChangedAt is { } changed && changed > pick.At &&
            !windowNow.Equals(pick.WindowTitle, StringComparison.OrdinalIgnoreCase))
            return new(null, $"Do you mean what we looked at earlier ({pick.Label}), or the window you're in now ({Shorten(windowNow)})?");

        return new(pick, null);
    }

    /// <summary>Search words for a subject: no email addresses, phone/account numbers or filler. Ticket numbers stay.</summary>
    /// <param name="byFrequency">For a whole window's text: the most repeated words, not the first ones (menus come first).</param>
    public static IReadOnlyList<string> Keywords(string text, bool byFrequency = false)
    {
        var clean = Regex.Replace(text ?? "", @"[\w.+-]+@[\w-]+(\.[\w-]+)+", " ");          // email addresses
        clean = Regex.Replace(clean, @"\+?\d[\d\s-]{7,}\d", " ");                             // phone / account numbers
        clean = Regex.Replace(clean, @"https?://\S+", " ");
        var words = Regex.Split(clean.ToLowerInvariant(), @"[^a-z0-9#]+")
            .Where(w => w.Length >= 3 && !Stop.Contains(w) && !(w.All(char.IsDigit) && w.Length > 6)).ToList();
        return (byFrequency
                ? words.GroupBy(w => w).Where(g => g.Count() > 1).OrderByDescending(g => g.Count()).Select(g => g.Key)
                : words.Distinct())
            .Take(10).ToList();
    }

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "this", "that", "from", "have", "has", "was", "were", "are", "you", "your", "what", "when", "where",
        "about", "into", "they", "them", "there", "been", "will", "would", "could", "should", "just", "looking", "outlook", "teams",
        "microsoft", "edge", "chrome", "window", "page", "inbox", "message", "email", "halo", "ticket", "please", "thanks", "hi", "re", "fw"
    };

    private static List<SubjectKind> NounKinds(string text)
    {
        var t = text.ToLowerInvariant();
        var kinds = new List<SubjectKind>();
        if (Regex.IsMatch(t, @"\b(this|that|the) (ticket|call|incident|job)\b")) kinds.Add(SubjectKind.Ticket);
        if (Regex.IsMatch(t, @"\b(this|that|the) (document|doc|file|spreadsheet|report)\b")) kinds.Add(SubjectKind.Document);
        if (Regex.IsMatch(t, @"\b(this|that|the) (error|message|email|screen|window|page|warning)\b")) kinds.Add(SubjectKind.Screen);
        if (Regex.IsMatch(t, @"\b(this|that|the) (task|objective|mission|job)\b")) { kinds.Add(SubjectKind.Task); kinds.Add(SubjectKind.Mission); }
        if (Regex.IsMatch(t, @"\b(this|that|the) project\b")) kinds.Add(SubjectKind.Project);
        return kinds;
    }

    private static string NounWord(string text) =>
        Regex.Match(text.ToLowerInvariant(), @"\b(?:this|that|the) (ticket|call|incident|job|document|doc|file|spreadsheet|report|error|message|email|screen|window|page|warning|task|objective|mission|project)\b") is { Success: true } m
            ? m.Groups[1].Value : "thing";

    private static string Shorten(string s) => s.Length <= 60 ? s : s[..59].TrimEnd() + "…";
}

/// <summary>The follow-ups that refer back to the context thread.</summary>
public static partial class ContextCommands
{
    public const string WorkingOn = "working-on", SeenBefore = "seen-before", Docs = "docs", Prepare = "prepare", Defer = "defer";

    public static GuardianCommandMatch? Parse(string text)
    {
        var exact = Regex.Replace(text.Trim().TrimEnd('.', '!', '?').Replace('’', '\''), @"^(?:hey\s+)?guardian[,:]?\s+", "", RegexOptions.IgnoreCase);
        var lower = exact.ToLowerInvariant();
        if (WorkingOnRegex().IsMatch(lower)) return new(GuardianCommandIntent.ContextFollowUp, WorkingOn);
        if (SeenBeforeRegex().IsMatch(lower)) return new(GuardianCommandIntent.ContextFollowUp, SeenBefore, Detail: exact);
        if (DocsRegex().IsMatch(lower)) return new(GuardianCommandIntent.ContextFollowUp, Docs, Detail: exact);
        if (PrepareRegex().IsMatch(lower)) return new(GuardianCommandIntent.ContextFollowUp, Prepare, Detail: exact);
        var defer = DeferRegex().Match(lower);
        if (defer.Success) return new(GuardianCommandIntent.ContextFollowUp, Defer, Detail: defer.Groups["when"].Success ? defer.Groups["when"].Value.Trim() : "tomorrow");
        return null;
    }

    [GeneratedRegex(@"^(?:so\s+)?what am i (?:working on|doing)(?: (?:right )?now| at the moment)?$|^what(?:'s| is) my current (?:task|work|focus)$|^what was i in the middle of$")]
    private static partial Regex WorkingOnRegex();

    [GeneratedRegex(@"^(?:have|has) (?:we|anyone|this|that|it) (?:ever )?(?:had|seen|encountered|come across|dealt with|happened|come up)(?: (?:this|that|it|one like (?:this|that)))?(?: (?:one|error|issue|problem|ticket))?(?: before)?$|^is (?:this|that|it) a known (?:issue|problem|error)$|^(?:has|did) (?:this|that|it) happen(?:ed)? before$|^(?:any|have we got any) history (?:on|for) (?:this|that|it)$")]
    private static partial Regex SeenBeforeRegex();

    [GeneratedRegex(@"^(?:find|get|show)(?: me)? (?:the )?(?:documentation|docs|kb|kb articles?|knowledge(?: base)?(?: articles?)?|instructions|guide|how-to)(?: for| on| about) (?:this|that|it)$|^(?:is there|have we got|do we have) (?:a |an |any )?(?:kb|kb articles?|documentation|docs|guide|how-to)(?: for| on| about) (?:this|that|it)$")]
    private static partial Regex DocsRegex();

    [GeneratedRegex(@"^(?:can you )?(?:get|set) (?:everything|it all|me|things) (?:ready|up)(?: so i can| to| for me to)? (?:investigate|look into|work on|dig into|fix|sort) (?:it|this|that)$|^(?:get|set) me up to (?:investigate|work on|look into|fix) (?:it|this|that)$|^(?:help me )?(?:get|be) ready to (?:investigate|work on|look into) (?:it|this|that)$|^help me (?:get this finished|finish this|finish it)$")]
    private static partial Regex PrepareRegex();

    [GeneratedRegex(@"^(?:actually,? |ok,? |okay,? )?(?:i'll|i will|let's|lets|we'll) (?:do|look at|pick up|deal with|sort|finish|investigate) (?:it|this|that)(?: (?<when>tomorrow|later|on (?:monday|tuesday|wednesday|thursday|friday)|next week|this afternoon|monday|tuesday|wednesday|thursday|friday))$|^(?:park|defer|leave|save) (?:it|this|that)(?: (?:till|until|for) (?<when>tomorrow|later|monday|tuesday|wednesday|thursday|friday|next week|this afternoon))?$")]
    private static partial Regex DeferRegex();
}

/// <summary>
/// "What am I working on?": what Guardian actually knows (a focus session running, the calendar block now) kept
/// apart from what it's inferring (the window in front, what was asked about recently). Pure, so it's tested.
/// </summary>
public static class WorkingOn
{
    public sealed record Inputs(string? Mission, TimeSpan MissionElapsed, string? CalendarNow, DateTime? CalendarUntil,
        string? Window, IReadOnlyList<Subject> Recent, DateTimeOffset Now);

    public static string Describe(Inputs i)
    {
        var confirmed = new List<string>();
        var likely = new List<string>();
        if (!string.IsNullOrWhiteSpace(i.Mission))
            confirmed.Add($"Focus session: {i.Mission}, {Math.Max(1, (int)i.MissionElapsed.TotalMinutes)} min in");
        if (!string.IsNullOrWhiteSpace(i.CalendarNow))
            confirmed.Add($"Calendar: {i.CalendarNow}{(i.CalendarUntil is { } u ? $" until {u:HH:mm}" : "")}");
        if (!string.IsNullOrWhiteSpace(i.Window)) likely.Add($"You're in {i.Window}");
        foreach (var s in i.Recent.Take(2))
            likely.Add($"{Ago(i.Now - s.At)} we looked at {s.Describe()}");

        if (confirmed.Count == 0 && likely.Count == 0)
            return "I can't tell: no focus session is running, nothing is in your calendar now, and I haven't seen what you're working on. Start a focus session or tell me what it is.";
        var sb = new StringBuilder();
        if (confirmed.Count > 0) sb.AppendLine("WHAT I KNOW").AppendLine(string.Join("\n", confirmed.Select(c => "• " + c)));
        if (likely.Count > 0)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine(confirmed.Count > 0 ? "WHAT ELSE I CAN SEE (a guess, not certain)" : "MY BEST GUESS (no focus session or calendar block to go on)")
              .AppendLine(string.Join("\n", likely.Select(l => "• " + l)));
        }
        return sb.ToString().TrimEnd();
    }

    private static string Ago(TimeSpan t) => t.TotalMinutes < 1 ? "Just now" : $"{(int)t.TotalMinutes} min ago";
}
