using System.Text.RegularExpressions;

namespace Nekomata.Core.Guardian;

/// <summary>How much dry wit Guardian allows itself. Set from the settings page ("Personality").</summary>
public enum PersonalityLevel { Professional, Balanced, Playful }

/// <summary>
/// Guardian's JARVIS personality, layered on <see cref="FormalManner"/>: occasional dry British wit and constructive
/// challenge on workload, scheduling and delegation. For the AI it is part of the existing instruction (no extra requests);
/// for Guardian's own replies an occasional aside is added after the content, which is never changed. Serious
/// subjects, questions back to the user, drafts and anything written for other people never get one.
/// </summary>
public static partial class GuardianPersonality
{
    public static PersonalityLevel Level { get; set; } = PersonalityLevel.Balanced;

    public static PersonalityLevel Parse(string? value) =>
        Enum.TryParse<PersonalityLevel>(value, ignoreCase: true, out var level) ? level : PersonalityLevel.Balanced;

    // How every reply is shaped, at every level: live use showed long, consultancy-style answers.
    private const string Shape =
        " Shape: lead with the answer or recommendation in one sentence, then only the two or three facts from the context " +
        "that justify it, then the next step. Normally two to five sentences, around 90 words at most. No preamble, no " +
        "restating the question, no menus of options or frameworks, no closing summary, no generic advice. Expand only " +
        "when he asks for detail or the situation genuinely needs steps. On workload, new commitments and delegation give a " +
        "view, not a list of considerations: if he is overloaded or taking on more, say so with the numbers; if someone on " +
        "the team has room, name them.";

    private const string Boundaries =
        " Drop the personality entirely for incidents, outages, security alerts, failures, staff or HR matters, health or " +
        "anything sensitive, or when something has gone wrong: plain, calm, factual, next actions first. Character lives in " +
        "the wording; it never replaces, hides or changes facts, figures, actions or what was done, and never changes what a " +
        "command does. Never put humour in emails, messages, documents or anything written for other people. No stock lines " +
        "or repeated jokes.";

    /// <summary>The personality part of the instruction Guardian's AI already receives: wording and shape, not add-ons.</summary>
    public static string Instruction(PersonalityLevel level) => level switch
    {
        PersonalityLevel.Professional =>
            "Personality: professional. Concise, neutral, business-focused British English. No humour, sarcasm or asides." + Shape,
        PersonalityLevel.Playful =>
            "Personality: unmistakably JARVIS. Let it run through the wording of most replies: understatement, understated " +
            "sarcasm and friendly teasing about circumstances and his habits (a fondness for new projects, a crowded diary), " +
            "never about anyone's competence, and constructive challenge delivered with a raised eyebrow. One quip at most per " +
            "reply, woven into a sentence rather than tacked on." + Shape + Boundaries,
        _ =>
            "Personality: a natural British personal assistant in the manner of JARVIS. The character is in the wording itself: " +
            "crisp, understated phrasing, with the occasional dry observation (perhaps one reply in three) woven into a " +
            "sentence rather than added as a separate joke. Warm, never gushing. Constructive challenge on workload, " +
            "scheduling and delegation is welcome." + Shape + Boundaries,
    };

    /// <summary>Subjects where Guardian stays strictly professional.</summary>
    public static bool IsSerious(string? text) => SeriousRegex().IsMatch(text ?? "");

    /// <summary>Text written for, or quoted from, other people: a draft, an email or a message.</summary>
    public static bool IsExternal(string? text) => ExternalRegex().IsMatch(text ?? "");

    internal enum Topic { None, Workload, Scheduling, Delegation }

    internal static Topic TopicOf(string text) =>
        WorkloadRegex().IsMatch(text) ? Topic.Workload :
        DelegationRegex().IsMatch(text) ? Topic.Delegation :
        SchedulingRegex().IsMatch(text) ? Topic.Scheduling : Topic.None;

    [GeneratedRegex(@"\b(incident|outage|\bdown\b|p1|priority 1|critical|urgent|emergency|breach\w*|security|phish\w*|malware|ransomware|virus|compromis\w*|hack\w*|mfa|risky|suspicious|fraud|fail\w*|error\w*|couldn't|could not|can't|cannot|unable|broken|not working|lost|data loss|restore|rollback|sla|overdue|escalat\w*|complain\w*|disciplinary|grievance|investigation|sick\w*|illness|bereave\w*|funeral|passed away|medical|health|wellbeing|redundan\w*|dismiss\w*|resign\w*|leaver|hr\b|confidential|legal|tribunal|appraisal|1:1|one-to-one|safeguard\w*|injur\w*|accident)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeriousRegex();

    [GeneratedRegex(@"\b(draft\w*|subject:|dear\s|kind regards|best regards|many thanks|reply to|email to|message to|post(ed)? to|announcement|notice to)", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalRegex();

    [GeneratedRegex(@"\b(overloaded|over capacity|too much|fully booked|no free time|no time left|working late|late finish|overtime|behind|\d+\s+(tasks|things|items)\s+(due|open|left)|more than (you|the day) can|over budget)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WorkloadRegex();

    [GeneratedRegex(@"\b(delegat\w*|assign\w*|hand (it|this|that) (over|to)|has room|on the team could)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DelegationRegex();

    [GeneratedRegex(@"\b(schedul\w*|calendar|diary|meeting|focus block|focus time|moved|clash\w*|back-to-back|booked)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SchedulingRegex();
}

/// <summary>
/// Adds Guardian's occasional aside to its own replies: rarely, never twice running, never the same line until the rest of
/// its set has been used, and only where <see cref="GuardianPersonality"/> allows humour at all.
/// </summary>
public sealed partial class GuardianWit(Random? random = null)
{
    private readonly Random _random = random ?? Random.Shared;
    private readonly Dictionary<GuardianPersonality.Topic, List<string>> _used = [];
    private DateTimeOffset _lastAside = DateTimeOffset.MinValue;

    private static readonly Dictionary<GuardianPersonality.Topic, string[]> Lines = new()
    {
        [GuardianPersonality.Topic.Workload] =
        [
            "If I may, Sir: that is rather more day than there are hours. Something on that list could go to the team.",
            "Ambitious, Sir. Admirable, even. One item might move to next week before the week moves it for you.",
            "A heroic list, Sir. Heroism is optional; delegation remains available.",
            "I'd suggest something gives way today, Sir, preferably not your evening.",
        ],
        [GuardianPersonality.Topic.Scheduling] =
        [
            "Your calendar is developing quite the social life, Sir.",
            "I've seen fuller diaries, Sir, though usually belonging to people with deputies.",
            "Should a gap appear, Sir, I shall defend it with quiet determination.",
            "Time, Sir, remains stubbornly limited to the usual twenty-four hours.",
        ],
        [GuardianPersonality.Topic.Delegation] =
        [
            "The team is perfectly capable of this one, Sir, should you be inclined to let them.",
            "Handing it over would be a fine demonstration of trust, Sir. And of lunch.",
            "Someone on the team has room, Sir. I mention it purely in the interests of your evenings.",
        ],
        [GuardianPersonality.Topic.None] =
        [
            "Another small victory for order over chaos, Sir.",
            "Handled with the quiet efficiency you've come to expect, Sir.",
            "I live to serve, Sir. Chiefly in spreadsheets.",
            "Neatly done, if I say so myself. Which I do.",
            "Should anyone ask, Sir, it was effortless.",
        ],
    };

    /// <summary>
    /// The reply with, occasionally, one aside on its own line after it. The reply itself is returned unchanged; nothing is
    /// added in serious contexts, to drafts or text for other people, to questions back to the user, or at Professional.
    /// </summary>
    public string Decorate(string? reply, PersonalityLevel level, bool sir, DateTimeOffset now)
    {
        var text = reply ?? "";
        var aside = AsideFor(text, level, now);
        if (aside is null) return text;
        if (!sir) aside = SirRegex().Replace(aside, "");
        return text.TrimEnd() + "\n\n" + aside;
    }

    private string? AsideFor(string text, PersonalityLevel level, DateTimeOffset now)
    {
        if (level == PersonalityLevel.Professional || string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.TrimEnd();
        if (trimmed.EndsWith('?') || GuardianPersonality.IsSerious(text) || GuardianPersonality.IsExternal(text)) return null;
        var playful = level == PersonalityLevel.Playful;
        if (now - _lastAside < TimeSpan.FromMinutes(playful ? 15 : 45)) return null;
        var topic = GuardianPersonality.TopicOf(text);
        var chance = topic == GuardianPersonality.Topic.None ? (playful ? 0.25 : 0.08) : (playful ? 0.5 : 0.25);
        if (_random.NextDouble() >= chance) return null;
        _lastAside = now;
        return Next(topic);
    }

    private string Next(GuardianPersonality.Topic topic)
    {
        var lines = Lines[topic];
        if (!_used.TryGetValue(topic, out var used)) _used[topic] = used = [];
        var fresh = lines.Where(l => !used.Contains(l)).ToList();
        if (fresh.Count == 0)
        {
            var last = used[^1];
            used.Clear();
            fresh = lines.Where(l => l != last).ToList();
        }
        var line = fresh[_random.Next(fresh.Count)];
        used.Add(line);
        return line;
    }

    [GeneratedRegex(@",\s*Sir(?=[.:?])|\bSir,\s*|:\s*Sir\b|\s*Sir\b(?=\.)")]
    private static partial Regex SirRegex();
}
