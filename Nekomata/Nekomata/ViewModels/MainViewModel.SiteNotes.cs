using System.IO;
using System.Text.Json;
using Nekomata.Integrations.MicrosoftGraph.Models;

namespace Nekomata.UI.ViewModels;

// Site visit notes (settings: "site-notes"). When a location block ends ("At the warehouse", "Travel to warehouse and
// discuss…"), the next time the user is at his desk (not locked, not on a call or in a meeting, within three hours) the
// typed quick-note box asks "ANYTHING AGREED AT THE WAREHOUSE?". What he types goes into the same Capture outcomes review
// as meeting notes: Guardian proposes actions and decisions there, and nothing is tracked until he approves it.
// Return trips ("Drive back to the office") aren't asked about.
public partial class MainViewModel
{
    private sealed record PendingSiteNote(string Id, string Title, DateTimeOffset Start, DateTimeOffset End);
    private readonly List<PendingSiteNote> _pendingSiteNotes = [];
    private readonly HashSet<string> _siteNotesAsked = new(StringComparer.Ordinal);

    private void QueueSiteNote(CalendarEvent block, DateTimeOffset now)
    {
        if (!FeatureOn("site-notes") || now - block.End > TimeSpan.FromHours(3) || !_siteNotesAsked.Add(block.Id)) return;
        var title = CleanCalendarObjectiveTitle(block.Subject);
        if (System.Text.RegularExpressions.Regex.IsMatch(title, @"^(drive|travel|head|walk|go|going|return(ing)?)( over)? back\b|^return(ing)? to\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return;
        _pendingSiteNotes.Add(new(block.Id, title, block.Start, block.End));
    }

    private void MaybePromptSiteNote(DateTimeOffset now)
    {
        _pendingSiteNotes.RemoveAll(p => now - p.End > TimeSpan.FromHours(3));
        if (_pendingSiteNotes.Count == 0 || _awaySince is not null || LiveCallReason() is not null || OffHoursActive || IsInitialLoading) return;
        if (CalendarEvents.Any(e => !e.IsAllDay && !e.IsNekomataManaged && e.Attendees.Count > 0 && e.Start <= now && e.End > now)) return;
        var site = _pendingSiteNotes[0];
        _pendingSiteNotes.RemoveAt(0);
        var place = SitePlace(site.Title);
        new Nekomata.UI.Windows.QuickNoteWindow(note => SiteNoteAsync(site, note),
            $"ANYTHING AGREED {place.ToUpperInvariant()}? · click to type · Enter to save · Esc to skip", passive: true).Show();
        Think($"Asked what was agreed {place}");
    }

    /// <summary>"At the warehouse" → "at the warehouse"; "Travel to warehouse and discuss…" → "at the warehouse".</summary>
    private static string SitePlace(string title)
    {
        var m = System.Text.RegularExpressions.Regex.Match(title, @"\b(?:to|at|visit(?:ing)?)\s+(?:the\s+)?(?<p>[A-Za-z][\w'&-]*(?:\s+(?:office|site|depot|branch|warehouse|centre|center))?)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? $"at the {m.Groups["p"].Value.ToLowerInvariant()}" : "on the visit";
    }

    private async Task SiteNoteAsync(PendingSiteNote site, string note)
    {
        note = note.Trim();
        if (note.Length == 0) return;
        var captureKey = $"meeting-capture:site:{site.Id}:{site.Start.UtcDateTime:O}";
        try
        {
            var path = MeetingCapturePath(captureKey);
            var capture = File.Exists(path)
                ? JsonSerializer.Deserialize<MeetingCapture>(await File.ReadAllTextAsync(path)) ?? new MeetingCapture()
                : new MeetingCapture();
            var line = "• " + note;
            capture.Notes = string.IsNullOrWhiteSpace(capture.Notes) ? line : capture.Notes.TrimEnd() + Environment.NewLine + line;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(capture));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception ex)
        {
            ShowPaletteResponse($"I couldn't save that note: {ex.Message}");
            return;
        }
        RaiseAttention(captureKey, "Meeting follow-through", "Info", $"Capture outcomes · {site.Title}",
            "Notes from your visit. Open to review them and propose actions and decisions. Nothing is tracked until approved.",
            "meeting_capture", site.Id);
        ShowPaletteResponse($"Noted from {site.Title}. It's waiting in Capture outcomes, where I'll propose actions and any follow-up for you to approve.");
    }
}
