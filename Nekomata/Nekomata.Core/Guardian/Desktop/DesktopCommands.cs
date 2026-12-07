using System.Text.RegularExpressions;
using Nekomata.Core.Guardian.Commands;

namespace Nekomata.Core.Guardian.Desktop;

/// <summary>
/// Guardian Desktop Control: the commands that act on the user's own PC, parsed deterministically into a small fixed set of
/// operations (open an app, bring a window forward, put two windows side by side, system volume, recent documents, a
/// file's folder). The AI never produces operating-system commands; anything it can't map here is not done.
/// Argument = the operation; Detail = what it applies to.
/// </summary>
public static partial class DesktopCommands
{
    public const string OpenApp = "open-app", Focus = "focus", Arrange = "arrange", Volume = "volume", Recent = "recent",
        OpenRecent = "open-recent", OpenFolder = "open-folder";

    public static GuardianCommandMatch? Parse(string text)
    {
        var exact = text.Trim().TrimEnd('.', '!', '?').Replace('’', '\'');
        Match m;
        if ((m = LaunchRegex().Match(exact)).Success && !m.Groups["app"].Value.Any(char.IsDigit))
            return new(GuardianCommandIntent.Desktop, OpenApp, Detail: Clean(m.Groups["app"].Value));
        if ((m = FocusRegex().Match(exact)).Success && !m.Groups["app"].Value.Any(char.IsDigit))
            return new(GuardianCommandIntent.Desktop, Focus, Detail: Clean(m.Groups["app"].Value));
        if ((m = ArrangeRegex().Match(exact)).Success)
        {
            var a = $"{m.Groups["sa"].Value.ToLowerInvariant()}:{Clean(m.Groups["a"].Value)}";
            var b = m.Groups["b"].Success ? $"{m.Groups["sb"].Value.ToLowerInvariant()}:{Clean(m.Groups["b"].Value)}" : "";
            return new(GuardianCommandIntent.Desktop, Arrange, Detail: b.Length > 0 ? $"{a}|{b}" : a);
        }
        if ((m = VolumeStepRegex().Match(exact)).Success)
            return new(GuardianCommandIntent.Desktop, Volume, Detail: m.Groups["dir"].Value.Equals("up", StringComparison.OrdinalIgnoreCase) ? "+10" : "-10");
        if ((m = VolumeSetRegex().Match(exact)).Success)
            return new(GuardianCommandIntent.Desktop, Volume, Detail: m.Groups["n"].Value);
        if (MuteRegex().IsMatch(exact)) return new(GuardianCommandIntent.Desktop, Volume, Detail: exact.StartsWith("un", StringComparison.OrdinalIgnoreCase) ? "unmute" : "mute");
        if ((m = RecentRegex().Match(exact)).Success)
            return new(GuardianCommandIntent.Desktop, Recent, Detail: $"{m.Groups["what"].Value.Trim()}|{m.Groups["when"].Value.Trim().ToLowerInvariant()}");
        if ((m = RecentListRegex().Match(exact)).Success)
            return new(GuardianCommandIntent.Desktop, Recent, Detail: $"|{m.Groups["when"].Value.Trim().ToLowerInvariant()}");
        if ((m = OpenRecentRegex().Match(exact)).Success)
            return new(GuardianCommandIntent.Desktop, OpenRecent, Minutes: int.Parse(m.Groups["n"].Value));
        if (OpenFolderRegex().IsMatch(exact)) return new(GuardianCommandIntent.Desktop, OpenFolder);
        return null;
    }

    /// <summary>"the budget spreadsheet" → words to match ("budget") and file types ("xlsx", "xls", "csv").</summary>
    public static (IReadOnlyList<string> Words, IReadOnlyList<string> Extensions) DescribeFile(string what)
    {
        var words = Regex.Split(what.ToLowerInvariant(), @"[^a-z0-9]+").Where(w => w.Length > 1).ToList();
        var extensions = new List<string>();
        foreach (var w in words.ToList())
        {
            string[]? kind = w switch
            {
                "spreadsheet" or "sheet" or "excel" or "workbook" => ["xlsx", "xls", "xlsm", "csv"],
                "document" or "doc" or "word" or "letter" or "report" => ["docx", "doc", "pdf", "rtf", "txt", "md"],
                "presentation" or "deck" or "slides" or "powerpoint" => ["pptx", "ppt"],
                "pdf" => ["pdf"],
                "file" or "thing" or "one" or "that" or "the" or "my" => [],
                _ => null
            };
            if (kind is null) continue;
            extensions.AddRange(kind);
            if (w is not ("report" or "letter")) words.Remove(w);
        }
        return (words.Where(w => w is not ("the" or "my" or "that" or "this" or "a")).ToList(), extensions.Distinct().ToList());
    }

    /// <summary>The day range for "yesterday", "today", "this morning", "last week", "on tuesday" (null = any time).</summary>
    public static (DateTime From, DateTime To)? When(string when, DateTime now)
    {
        var today = now.Date;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        if (when is "today" or "this morning" or "this afternoon" or "earlier") return (today, today.AddDays(1));
        if (when == "yesterday") return (today.AddDays(-1), today);
        if (when == "last week") return (monday.AddDays(-7), monday);
        if (when.StartsWith("on ", StringComparison.Ordinal) && Enum.TryParse<DayOfWeek>(when[3..], true, out var dow))
        {
            var back = ((int)today.DayOfWeek - (int)dow + 7) % 7;
            if (back == 0) back = 7; // "on Thursday" said on a Thursday means last Thursday
            return (today.AddDays(-back), today.AddDays(-back + 1));
        }
        return null;
    }

    private static string Clean(string s) => Regex.Replace(s.Trim(), @"^(?:the|my)\s+", "", RegexOptions.IgnoreCase).Trim();

    [GeneratedRegex(@"^(?:(?:guardian,?\s+)?(?:please\s+|can you\s+|could you\s+)?)(?:launch|run|fire up|load up|start up|boot up|open up)\s+(?:the\s+|my\s+)?(?<app>[\w .&+'-]{2,40}?)(?:\s+app|\s+for me|\s+please)?$", RegexOptions.IgnoreCase)]
    private static partial Regex LaunchRegex();

    [GeneratedRegex(@"^(?:(?:guardian,?\s+)?(?:please\s+|can you\s+|could you\s+)?)(?:(?:bring|pull)\s+(?:the\s+|my\s+)?(?<app>[\w .&+'-]{2,40}?)\s+(?:to the front|to the top|forward|up front|back up)|(?:switch|swap|flip|jump)\s+(?:over\s+|back\s+)?to\s+(?:the\s+|my\s+)?(?<app>[\w .&+'-]{2,40}?))$", RegexOptions.IgnoreCase)]
    private static partial Regex FocusRegex();

    [GeneratedRegex(@"^(?:(?:guardian,?\s+)?(?:please\s+|can you\s+)?)(?:put|move|snap|place)\s+(?<a>[\w .&+'-]{2,40}?)\s+on the (?<sa>left|right)(?:\s*(?:,|and|,\s*and)\s*(?:put\s+|move\s+)?(?<b>[\w .&+'-]{2,40}?)\s+on the (?<sb>left|right))?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArrangeRegex();

    [GeneratedRegex(@"^(?:turn|put)\s+(?:the\s+)?(?:pc\s+|computer\s+|system\s+|laptop\s+|sound\s+)?(?:volume|sound)\s+(?<dir>up|down)$|^(?:turn|put)\s+(?:the\s+)?(?:volume|sound|pc|computer|laptop)\s+(?<dir>up|down)$|^(?:pc|computer|system|laptop)\s+volume\s+(?<dir>up|down)$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeStepRegex();

    [GeneratedRegex(@"^(?:set\s+(?:the\s+)?)?(?:pc|computer|system|laptop)\s+volume\s+(?:to\s+)?(?<n>\d{1,3})(?:\s*(?:%|percent))?$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeSetRegex();

    [GeneratedRegex(@"^(?:un)?mute(?:\s+(?:the\s+|my\s+)?(?:pc|computer|laptop|sound|audio|speakers|volume))?$", RegexOptions.IgnoreCase)]
    private static partial Regex MuteRegex();

    [GeneratedRegex(@"^(?:find|show|get|open|where(?:'s| is))\s+(?:me\s+)?(?:that|the|my)\s+(?<what>[\w .&'-]+?)\s+(?:i|we)\s+(?:was\s+|were\s+|have been\s+|'ve been\s+|had\s+)?(?:working on|editing|looking at|open|opened|edited|worked on|using|in)(?:\s+(?<when>yesterday|today|this morning|this afternoon|earlier|last week|on (?:monday|tuesday|wednesday|thursday|friday|saturday|sunday)))?$", RegexOptions.IgnoreCase)]
    private static partial Regex RecentRegex();

    [GeneratedRegex(@"^(?:(?:show|list)\s+(?:me\s+)?)?(?:my\s+)?recent\s+(?:files|documents|docs)(?:\s+(?:from\s+)?(?<when>yesterday|today|this morning|last week))?$|^what (?:files|documents) (?:was i|did i have|have i been) (?:working on|open|using)(?:\s+(?<when>yesterday|today|this morning|last week))?$", RegexOptions.IgnoreCase)]
    private static partial Regex RecentListRegex();

    [GeneratedRegex(@"^open\s+(?:file|document|doc|number|no\.?)\s*#?(?<n>\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex OpenRecentRegex();

    [GeneratedRegex(@"^(?:open|show)\s+(?:me\s+)?(?:the\s+)?(?:folder|location)\s+(?:containing|for|with|of)\s+(?:this|that|the|it)(?:\s+(?:file|document|doc))?$|^(?:show|open|find)\s+(?:this|that|it)\s+in\s+(?:file\s+)?explorer$|^where is (?:this|that) (?:file|document) saved$", RegexOptions.IgnoreCase)]
    private static partial Regex OpenFolderRegex();
}

/// <summary>Picks the best match for a spoken name among installed apps (Start menu shortcuts) or open windows.</summary>
public static class AppMatcher
{
    /// <summary>Common names → what the Start menu or the process calls them.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Aliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["visual studio"] = ["visual studio 2022", "visual studio 2026", "visual studio", "devenv"],
        ["vs"] = ["visual studio 2022", "visual studio 2026", "visual studio", "devenv"],
        ["vs code"] = ["visual studio code", "code"], ["vscode"] = ["visual studio code", "code"], ["code"] = ["visual studio code", "code"],
        ["teams"] = ["microsoft teams", "ms-teams", "teams"], ["outlook"] = ["outlook (new)", "outlook", "olk"],
        ["word"] = ["word", "winword"], ["excel"] = ["excel"], ["powerpoint"] = ["powerpoint", "powerpnt"],
        ["edge"] = ["microsoft edge", "msedge"], ["browser"] = ["microsoft edge", "msedge", "google chrome", "chrome"],
        ["chrome"] = ["google chrome", "chrome"], ["explorer"] = ["file explorer", "explorer"], ["file explorer"] = ["file explorer", "explorer"],
        ["files"] = ["file explorer", "explorer"], ["terminal"] = ["terminal", "windows terminal", "windowsterminal"],
        ["ssms"] = ["sql server management studio", "ssms"], ["sql"] = ["sql server management studio", "ssms"],
        ["spotify"] = ["spotify"], ["notepad"] = ["notepad"], ["onenote"] = ["onenote"],
        ["github"] = ["github desktop"], ["calculator"] = ["calculator", "calculatorapp"], ["settings"] = ["settings"],
    };

    private static readonly string[] Noise = ["uninstall", "help", "readme", "release notes", "documentation", "license", "website", "manual"];

    /// <summary>The best of <paramref name="names"/> for <paramref name="spoken"/>, or null. Exact beats starts-with beats contains; shorter wins.</summary>
    public static string? Best(string spoken, IEnumerable<string> names)
    {
        var wanted = Normalise(spoken);
        if (wanted.Length < 2) return null;
        var candidates = names.Where(n => !Noise.Any(x => n.Contains(x, StringComparison.OrdinalIgnoreCase))).ToList();
        var terms = (Aliases.TryGetValue(wanted, out var alias) ? alias : []).Append(wanted).Select(Normalise).Distinct().ToList();
        foreach (var term in terms)
        {
            var exact = candidates.FirstOrDefault(n => Normalise(n) == term);
            if (exact is not null) return exact;
        }
        foreach (var term in terms)
        {
            var starts = candidates.Where(n => Normalise(n).StartsWith(term + " ", StringComparison.Ordinal) || Normalise(n).StartsWith(term, StringComparison.Ordinal) && term.Length >= 4)
                .OrderBy(n => n.Length).FirstOrDefault();
            if (starts is not null) return starts;
        }
        if (wanted.Length < 4) return null;
        return candidates.Where(n => (" " + Normalise(n) + " ").Contains(" " + wanted + " ", StringComparison.Ordinal)).OrderBy(n => n.Length).FirstOrDefault();
    }

    public static string Normalise(string s) =>
        string.Join(' ', Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9+#]+", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>"Set the scene": what the user says when his situation changes, mapped to a protocol (existing routines).</summary>
public static class SceneRoutines
{
    private static readonly (string Protocol, string[] Phrases)[] Map =
    [
        ("morning", ["i'm starting work", "im starting work", "starting work", "i'm starting", "let's get started", "lets get started", "time to start work", "i'm in", "start my day", "let's start the day"]),
        ("focus", ["i need to concentrate", "i need to focus", "i'm concentrating", "i need some focus time", "i need to get my head down", "heads down", "do not disturb me", "leave me alone for a bit"]),
        ("meeting", ["i'm going into a meeting", "im going into a meeting", "going into a meeting", "heading into a meeting", "i'm off to a meeting", "meeting time", "i'm about to go into a meeting"]),
        ("back", ["i'm back", "im back", "i'm back at my desk", "back at my desk", "i've just got back", "i'm back now", "back now"]),
        ("end of day", ["i'm finishing for today", "im finishing for today", "i'm finishing for the day", "finishing for today", "i'm done for the day", "i'm done for today", "that's me done", "that's me for today", "i'm heading home", "calling it a day", "i'm off home", "finishing up for the day"]),
        ("development", ["get my development environment ready", "get my dev environment ready", "set up my dev environment", "set up my development environment", "dev environment", "development environment", "get me set up for development", "set up for coding"]),
    ];

    public static string? ProtocolFor(string text)
    {
        var key = text.Trim().TrimEnd('.', '!', '?').Replace('’', '\'').ToLowerInvariant();
        key = Regex.Replace(key, @"^(?:hey\s+)?guardian[,:]?\s+", "");
        return Map.FirstOrDefault(m => m.Phrases.Contains(key)).Protocol;
    }
}
