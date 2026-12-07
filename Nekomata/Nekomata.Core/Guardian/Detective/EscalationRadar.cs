using System.Text.RegularExpressions;

namespace Nekomata.Core.Guardian.Detective;

/// <summary>
/// The escalation radar: someone who's getting frustrated, spotted before they go over your head. From messages
/// Guardian already reads (email and Teams): the same person chasing the same thing again and again,
/// frustrated or escalating language, and mentions of going to a manager. Only people
/// with real signals are flagged, with the evidence. Read-only; a reply is only ever drafted. Pure, so it's tested.
/// Only the sender's own words are scored: quoted history and signatures are cut first (<see cref="Clean"/>), so your
/// earlier "still chasing the supplier" or a sign-off like "Operations Director" can't flag anyone. Thread volume and pace
/// only add weight; nobody is flagged without chasing, frustrated or escalating words of their own.
/// </summary>
public static partial class EscalationRadar
{
    public sealed record Message(string Person, string Address, DateTimeOffset At, string Subject, string Text, string Channel);
    /// <param name="Escalating">They talk of escalating or going over your head: an operational alert, not just tone.</param>
    public sealed record Flag(string Person, string Address, int Score, IReadOnlyList<string> Evidence, DateTimeOffset LastAt,
        bool Escalating = false)
    {
        public string Title => Escalating ? $"{Person} is talking about escalating" : $"{Person} may be getting frustrated";
        public string Detail => string.Join("\n", Evidence.Select(e => "• " + e));
    }

    public const int Threshold = 5;

    /// <summary>
    /// What the routine half-hourly run may raise unasked. Chasing and frustrated tone alone are routine and stay quiet unless
    /// "frustration-alerts" is on; someone talking about escalating is an operational alert and is always raised.
    /// Asking ("who's getting frustrated?") still shows every flag.
    /// </summary>
    public static IReadOnlyList<Flag> Proactive(IEnumerable<Flag> flags, bool frustrationAlerts) =>
        flags.Where(f => frustrationAlerts || f.Escalating).ToList();

    /// <summary>
    /// The kinds of signal behind a flag, without the words: kept as evidence for a flag that wasn't raised, so detection
    /// can be reviewed later without storing anyone's message text.
    /// </summary>
    public static IReadOnlyList<string> EvidenceKinds(Flag flag) => flag.Evidence.Select(e =>
        e.StartsWith("Chasing:", StringComparison.Ordinal) ? "chasing" :
        e.StartsWith("Frustrated:", StringComparison.Ordinal) ? "frustrated-tone" :
        e.StartsWith("Talking about escalating", StringComparison.Ordinal) ? "escalating" :
        e.Contains("in the last 24 hours", StringComparison.Ordinal) ? "volume" :
        e.Contains(" messages about ", StringComparison.Ordinal) ? "repeated-thread" : "other").Distinct().ToList();
    /// <summary>"Who's getting frustrated?" runs the radar now; "ignore Kev on the radar" leaves someone out.</summary>
    public static Nekomata.Core.Guardian.Commands.GuardianCommandMatch? ParseCommand(string text)
    {
        var t = Regex.Replace(text.Trim().TrimEnd('.', '!', '?').Replace('\u2019', '\'').ToLowerInvariant(), @"^(?:hey\s+)?guardian[,:]?\s+", "");
        if (Regex.IsMatch(t, @"^(?:who(?:'s| is) (?:getting )?(?:frustrated|annoyed|angry|upset|fed up)|is anyone (?:getting )?(?:frustrated|annoyed|angry|upset)|escalation radar|anyone about to escalate|who(?:'s| is) chasing(?: me)?)$"))
            return new(Nekomata.Core.Guardian.Commands.GuardianCommandIntent.Detective, "radar");
        var ignoreRadar = Regex.Match(t, @"^(?:ignore|don't flag|dont flag|leave out) (?<p>.+?) (?:on|from) (?:the )?(?:escalation )?radar$");
        if (ignoreRadar.Success)
            return new(Nekomata.Core.Guardian.Commands.GuardianCommandIntent.Detective, "radar-ignore", Detail: System.Globalization.CultureInfo.GetCultureInfo("en-GB").TextInfo.ToTitleCase(ignoreRadar.Groups["p"].Value));
        return null;
    }

    public static readonly TimeSpan Window = TimeSpan.FromDays(5);

    public static IReadOnlyList<Flag> Assess(IReadOnlyList<Message> messages, DateTimeOffset now,
        IEnumerable<string>? ignore = null)
    {
        var skip = new HashSet<string>(ignore ?? [], StringComparer.OrdinalIgnoreCase);
        var flags = new List<Flag>();
        foreach (var person in messages.Where(m => m.At >= now - Window && m.Person.Length > 0 && !skip.Contains(m.Person) && !skip.Contains(m.Address))
                     .GroupBy(m => m.Address.Length > 0 ? m.Address.ToLowerInvariant() : m.Person.ToLowerInvariant()))
        {
            var list = person.Select(m => m with { Text = Clean(m.Text) }).OrderBy(m => m.At).ToList();
            var name = list[^1].Person;
            var evidence = new List<string>();
            var score = 0;

            // Chasing: several messages on the same thread.
            var threads = list.GroupBy(m => ThreadKey(m.Subject)).Where(g => g.Count() >= 2).OrderByDescending(g => g.Count()).ToList();
            foreach (var thread in threads.Take(2))
            {
                var n = thread.Count();
                score += n >= 3 ? 3 : 2;
                evidence.Add($"{n} messages about \"{Shorten(thread.First().Subject)}\" since {thread.First().At.LocalDateTime:ddd HH:mm}");
            }
            var chases = list.Where(m => ChaseRegex().IsMatch(m.Text) || ChaseRegex().IsMatch(m.Subject)).ToList();
            if (chases.Count > 0) { score += Math.Min(3, chases.Count); evidence.Add($"Chasing: \"{Quote(chases[^1].Text, ChaseRegex())}\" ({chases[^1].At.LocalDateTime:ddd HH:mm}, {chases[^1].Channel})"); }
            var frustrated = list.Where(m => FrustrationRegex().IsMatch(m.Text) || FrustrationRegex().IsMatch(m.Subject)).ToList();
            if (frustrated.Count > 0) { score += 2 + Math.Min(2, frustrated.Count - 1); evidence.Add($"Frustrated: \"{Quote(frustrated[^1].Text, FrustrationRegex())}\""); }
            var escalating = list.Where(m => EscalationRegex().IsMatch(m.Text)).ToList();
            if (escalating.Count > 0) { score += 3; evidence.Add($"Talking about escalating: \"{Quote(escalating[^1].Text, EscalationRegex())}\""); }
            if (list.Count(m => m.At >= now.AddHours(-24)) >= 3) { score += 1; evidence.Add($"{list.Count(m => m.At >= now.AddHours(-24))} messages in the last 24 hours"); }

            // Messages alone, without chasing or tone in their own words, are just a busy correspondent.
            if (chases.Count == 0 && frustrated.Count == 0 && escalating.Count == 0) continue;
            if (score < Threshold) continue;
            flags.Add(new Flag(name, list[^1].Address, score, evidence, list[^1].At, escalating.Count > 0));
        }
        return flags.OrderByDescending(f => f.Score).ToList();
    }

    /// <summary>
    /// The sender's own words: HTML stripped, then cut at the first sign of quoted history ("From:", "-----Original
    /// Message", "On … wrote:", "&gt;" lines) or a sign-off ("Kind regards", "Regards,", "Best wishes", "Sent from my…"),
    /// so the signature block and the thread underneath aren't scored.
    /// </summary>
    public static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = text.Contains('<') ? Regex.Replace(text, "<[^>]+>", " ") : text;
        t = System.Net.WebUtility.HtmlDecode(t);
        var cut = QuotedOrSignatureRegex().Match(t);
        if (cut.Success) t = t[..cut.Index];
        return Regex.Replace(t, @"\s+", " ").Trim();
    }

    public static string ThreadKey(string subject) =>
        Regex.Replace(subject.ToLowerInvariant(), @"^(\s*(re|fw|fwd|aw)\s*:\s*)+|\[[^\]]*\]|\s+", " ").Trim();

    private static string Quote(string text, Regex rx)
    {
        var m = rx.Match(text);
        if (!m.Success) return Shorten(text);
        var start = Math.Max(0, text.LastIndexOfAny(['.', '!', '?', '\n'], m.Index) + 1);
        var end = text.IndexOfAny(['.', '!', '?', '\n'], m.Index + m.Length);
        var sentence = text[start..(end < 0 ? text.Length : end + 1)].Trim();
        return Shorten(sentence, 110);
    }

    private static string Shorten(string s, int max = 60) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    // Chasing: asking again for something they're waiting on. Not "again" on its own ("thanks again", "try again"), "how
    // long" or a plain "following up", which are everyday wording.
    [GeneratedRegex(@"\b(any (update|news|progress)|chasing (this|up|again|for|on)|chase (this|up)|still (waiting|not (working|fixed|resolved|sorted|done)|no (response|reply|update|news)|hasn't been|haven't (heard|had))|follow(ing)? up again|(heard|had) nothing|not heard (anything|back)|no (response|reply|update) (yet|so far|from)|(second|third|fourth|fifth) time (i've|i have|i'm|of|that i've|asking|this has|it has)|(asked|emailed|raised|chased|reported) (this |it )?(twice|three times|several times|a few times|multiple times|again)|is (anyone|someone|anybody) (looking at|working on|dealing with) (this|it))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ChaseRegex();

    // Frustration in their own words. Urgency on its own ("asap", "urgently") isn't frustration, and "sorry to annoy you"
    // is politeness.
    [GeneratedRegex(@"\b(frustrat\w*|unacceptable|not acceptable|ridiculous|not good enough|disappointed|disappointing|fed up|(really|very|getting|so|extremely) annoy\w*|annoying|days now|weeks now|getting nowhere|waste of (my |our )?time|can't (do|work|get on with) (my|our|any) (job|work)|still broken|losing (money|customers|sales|business|orders)|very poor|poor service|appalling|shocking)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FrustrationRegex();

    // Escalating means taking it to someone more senior. Job titles on their own ("Operations Director", "MD") are
    // usually a signature, and "complaint" is everyday business language, so neither counts without that intent.
    [GeneratedRegex(@"\b(escalat(e|ing) (this|it|the matter|the issue)(?! (to|with) (the |our |your )?(supplier|vendor|third party|manufacturer|microsoft|support))|(will|going to|have to|need to) escalate(?! (this |it )?(to|with) (the |our |your )?(supplier|vendor|third party|manufacturer|microsoft|support))|escalated (this |it )?(to|with) (your|my|the|a) (manager|boss|director|head|md|ceo|line manager|senior)|speak(ing)? to (your|the|a) (manager|boss|head|director|supervisor)|raise (this|it) with (your|my|the) (manager|boss|director|head|md|ceo|board)|formal complaint|make a complaint|log a complaint|(go|going|went) (above|over) your head|over your head|take (this|it) further)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EscalationRegex();

    // Where the sender's own words end: quoted history, then the usual sign-offs.
    [GeneratedRegex(@"(^|\n)\s*>|\bFrom:\s|-{2,}\s*Original Message|_{8,}|\bOn\s[^\n]{4,80}?\swrote:|\b(Kind|Best|Warm|Many) regards\b|\bRegards,|\bBest wishes\b|\bSent from my\b|\bGet Outlook for\b", RegexOptions.IgnoreCase)]
    private static partial Regex QuotedOrSignatureRegex();
}
