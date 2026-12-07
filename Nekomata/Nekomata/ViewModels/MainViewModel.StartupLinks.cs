using Microsoft.Extensions.DependencyInjection;
using Nekomata.Models.Planning;

namespace Nekomata.UI.ViewModels;

// Start-of-day pages (settings: "startup-links", list under START-OF-DAY PAGES). On the first start of each working
// day, Guardian opens the pages listed in Settings, in the default browser. Restarts and updates
// later the same day don't open them again. "Open my pages" opens them on demand.
public partial class MainViewModel
{
    private async Task OpenStartupLinksAsync(bool automatic)
    {
        var today = DateTime.Today;
        if (automatic)
        {
            var hours = _services.GetRequiredService<WorkingDaySettings>();
            if (!FeatureOn("startup-links") || today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                Prefs.StartupLinksOpenedOn == today || DateTime.Now >= hours.GetEnd(today) || DateTime.Now.Hour < 6) return;
        }
        var urls = Prefs.StartupLinks.Select(ResolveStartupLink).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (urls.Count == 0)
        {
            if (!automatic) ShowPaletteResponse("There are no start-of-day pages set. Add them in Settings, under Start-of-day pages.");
            return;
        }
        Prefs.StartupLinksOpenedOn = today;
        SaveJson(GuardianPreferencesPath, Prefs);
        foreach (var url in urls)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Couldn't open {url}: {ex.Message}"); }
            await Task.Delay(800); // let the browser take one tab at a time
        }
        if (automatic) RecordDone($"Opened your start-of-day pages ({urls.Count}).");
        else ShowPaletteResponse($"Opened {urls.Count} page{(urls.Count == 1 ? "" : "s")}.");
    }

    private string? ResolveStartupLink(string link)
    {
        link = link.Trim();
        if (link.Length == 0) return null;
        var url = link.Contains("://", StringComparison.Ordinal) ? link : "https://" + link;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri.AbsoluteUri : null;
    }
}
