using System.Text.RegularExpressions;

namespace Nekomata.Core.Guardian.Anticipation;

/// <summary>
/// One calendar attendee as the calendar mapper formats it: "Name &lt;address&gt;", a bare address or a bare name. Parsed
/// so that matching uses the real address and domain: unparsed, "Brandon Van Heerden &lt;brandon@trycare.co.uk&gt;" has the
/// domain "trycare.co.uk&gt;", which isn't the user's own, so every internal Trycare ticket matched the meeting.
/// </summary>
public sealed partial record MeetingAttendee(string Name, string Address)
{
    public string Domain => Address.Contains('@') ? Address[(Address.LastIndexOf('@') + 1)..].ToLowerInvariant() : "";
    public string LocalPart => Address.Contains('@') ? Address[..Address.LastIndexOf('@')].ToLowerInvariant() : "";

    /// <summary>The name if there is one, else the address.</summary>
    public string Display => Name.Length > 0 ? Name : Address;

    public static MeetingAttendee Parse(string? value)
    {
        var text = (value ?? "").Trim();
        var match = Angle().Match(text);
        if (match.Success) return new(Clean(match.Groups["name"].Value), match.Groups["address"].Value.Trim());
        return text.Contains('@') && !text.Contains(' ') ? new("", text) : new(Clean(text), "");
    }

    /// <summary>True for an attendee in the same organisation as <paramref name="myAddress"/> (same email domain).</summary>
    public bool IsInternalTo(string myAddress)
    {
        var mine = Parse(myAddress).Domain;
        return mine.Length > 0 && Domain.Equals(mine, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsSameAs(string myAddress) =>
        Address.Length > 0 && Address.Equals(Parse(myAddress).Address, StringComparison.OrdinalIgnoreCase);

    private static string Clean(string name) => name.Trim().Trim('"', '\'').Trim();

    [GeneratedRegex(@"^(?<name>.*?)\s*<(?<address>[^<>\s]+@[^<>\s]+)>$")]
    private static partial Regex Angle();
}
