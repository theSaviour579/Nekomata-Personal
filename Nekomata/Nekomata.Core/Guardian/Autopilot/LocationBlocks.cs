using System.Text.RegularExpressions;

namespace Nekomata.Core.Guardian.Autopilot;

/// <summary>
/// Blocks that say where the user is rather than what he's doing ("Travel to warehouse…", "At the warehouse", "Site visit").
/// They are never nudged, never counted as missed or moved, and are ticked off when they end. "At the warehouse till 2"
/// typed in creates one from now.
/// </summary>
public static partial class LocationBlocks
{
    public static bool IsLocation(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var t = title.Trim();
        var dot = t.IndexOf('·'); // calendar subjects carry a prefix: "Guardian · Travel to warehouse"
        if (dot >= 0) t = t[(dot + 1)..].Trim();
        return TravelRegex().IsMatch(t) || OnSiteRegex().IsMatch(t) || PlaceRegex().IsMatch(t);
    }

    /// <summary>"at the warehouse till 2", "I'm at the warehouse until 14:30", "on site at Bolton for 2 hours".</summary>
    public static (string Title, DateTime Until)? ParseAt(string? text, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = AtRegex().Match(text.Trim().TrimEnd('.', '!'));
        if (!m.Success) return null;
        var place = m.Groups["place"].Value.Trim();
        if (place.Length < 2 || NotAPlaceRegex().IsMatch(place)) return null;

        DateTime until;
        if (m.Groups["time"].Success)
        {
            var time = m.Groups["time"].Value.Trim().ToLowerInvariant().Replace(" ", "");
            var pm = time.EndsWith("pm"); var am = time.EndsWith("am");
            time = time.TrimEnd('a', 'p', 'm');
            var parts = time.Split(':', '.');
            if (!int.TryParse(parts[0], out var hour) || hour > 23) return null;
            var minute = parts.Length > 1 && int.TryParse(parts[1], out var mm) && mm < 60 ? mm : 0;
            if (pm && hour < 12) hour += 12;
            if (am && hour == 12) hour = 0;
            // "till 2" in a working day means 14:00.
            if (!pm && !am && hour is >= 1 and <= 7) hour += 12;
            until = now.Date.AddHours(hour).AddMinutes(minute);
            if (until <= now && !am && !pm && hour < 12) until = until.AddHours(12);
        }
        else
        {
            var amount = m.Groups["n"].Value.ToLowerInvariant();
            var unit = m.Groups["unit"].Value.ToLowerInvariant();
            double n = amount switch { "a" or "an" => 1, "half an" => 0.5, _ => double.TryParse(amount, out var v) ? v : 0 };
            if (n <= 0) return null;
            until = now.Add(unit.StartsWith('m') ? TimeSpan.FromMinutes(n) : TimeSpan.FromHours(n));
        }
        if (until <= now || until - now > TimeSpan.FromHours(12)) return null;
        var title = Regex.IsMatch(place, @"^(the|a|an)\s", RegexOptions.IgnoreCase) || char.IsUpper(place[0])
            ? $"At {place}" : $"At the {place}";
        return (title, until);
    }

    [GeneratedRegex(@"^(travel(l?ing)?|drive|driving|commute|commuting|head(ing)?( over| back)?|go(ing)?( over| back)?|walk(ing)?( over| back)?|return(ing)?)\s+(over\s+|back\s+)?to\b", RegexOptions.IgnoreCase)]
    private static partial Regex TravelRegex();

    [GeneratedRegex(@"\b(on[ -]?site|site visit|visit(ing)? (the )?(warehouse|site|depot|branch|clinic|practice|store|office|supplier|customer)|out of (the )?office|working from (home|the \w+)|wfh)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OnSiteRegex();

    [GeneratedRegex(@"^(at|in) (the )?(warehouse|depot|branch|site|clinic|practice|store|shop|head office|hq|other office|data ?cent(re|er))\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceRegex();

    [GeneratedRegex(@"^(?:(?:i'?m|i am|i’m|we'?re|we’re)\s+)?(?:(?:on ?site|over|back|out)\s+)?(?:at|in)\s+(?<place>.+?)\s+(?:(?:till|til|until|to)\s+(?<time>\d{1,2}(?:[:.]\d{2})?\s*(?:am|pm)?)|for\s+(?<n>\d+(?:\.\d+)?|an?|half an)\s+(?<unit>hours?|hrs?|minutes?|mins?))$", RegexOptions.IgnoreCase)]
    private static partial Regex AtRegex();

    [GeneratedRegex(@"^(a |the )?(meeting|call|focus|session|block|the moment|least|work)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotAPlaceRegex();
}
