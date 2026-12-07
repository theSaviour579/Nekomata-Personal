using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Guardian;
using Nekomata.Data.Repositories;
using Nekomata.Models.Guardian;

namespace Nekomata.UI.ViewModels;

// Needs you was raising ~17 items a working day and the user opened about 1%. Two fixes here:
//   * a source he's been shown 8+ times in 30 days and never opened is quietened: its routine items wait for the briefing
//     instead of Needs you (critical/high never; Guardian's own checks never; "stop quietening <source>" or
//     "that was important" brings it back). Each newly quietened source is listed in Done for you, so it's never silent.
//   * the scorecard now says how many were actually shown, and breaks it down by source.
public partial class MainViewModel
{
    private IReadOnlySet<string> _quietSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _quietSourcesAt = DateTimeOffset.MinValue;
    private bool _quietRefreshing;
    private HashSet<string>? _keepLoud;

    // needs-you-keep.json and needs-you-quietened.json are read and written through NeedsYouPreferences (A1.1): a file that
    // can't be read is kept and reported once, and is never replaced by an empty list.
    private HashSet<string> KeepLoud => _keepLoud ??= NeedsYouPreferences.LoadKeepLoud().Values;

    private IEnumerable<string> LoudByFeedback() => InterruptionPreferences
        .Where(p => p.Value.Adjustment > 0)
        .Select(p => p.Key.Split('|')[0]);

    private Nekomata.Models.Guardian.GuardianInterruptionDecision ApplyQuietSources(
        Nekomata.Models.Guardian.GuardianInterruptionDecision routing, string source, string severity)
    {
        if (DateTimeOffset.Now - _quietSourcesAt > TimeSpan.FromHours(1)) _ = RefreshQuietSourcesAsync();
        if (!_quietSources.Contains(source.Trim())) return routing;
        if (severity.Equals("Critical", StringComparison.OrdinalIgnoreCase) || severity.Equals("High", StringComparison.OrdinalIgnoreCase)) return routing;
        if (routing.Route is not (GuardianInterruptionRoute.Immediate or GuardianInterruptionRoute.NaturalBreak)) return routing;
        return routing with
        {
            Route = GuardianInterruptionRoute.Briefing,
            Explanation = $"Quietened: you haven't opened any of the recent {source} items, so this waits for your briefing. {routing.Explanation}".Trim()
        };
    }

    private async Task RefreshQuietSourcesAsync()
    {
        if (_quietRefreshing) return;
        _quietRefreshing = true;
        try
        {
            var now = DateTimeOffset.Now;
            var events = await _services.GetRequiredService<IWorkdayEventRepository>().GetBetweenAsync(now - AttentionNoise.Window, now, 5000);
            var keep = KeepLoud.Concat(LoudByFeedback()).ToList();
            var quiet = AttentionNoise.QuietSources(events, now, keep);
            var announced = NeedsYouPreferences.LoadQuietenedAnnounced();
            // If the announced list can't be read it's kept as it is (and reported once); skip announcing rather than
            // repeating every quietened source each hour.
            if (announced.Usable)
            {
                foreach (var added in quiet.Where(s => !announced.Values.Contains(s)))
                    RecordDone($"Quietened {added} in Needs you: none of the recent ones were opened. They'll wait for your briefing; say \"stop quietening {added}\" to undo.");
                NeedsYouPreferences.SaveQuietenedAnnounced(quiet); // announce again if one drops out and comes back
            }
            _quietSources = quiet;
            _quietSourcesAt = now;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Quiet sources refresh failed safely: {ex.Message}"); _quietSourcesAt = DateTimeOffset.Now; }
        finally { _quietRefreshing = false; }
    }

    private async Task KeepSourceLoudAsync(string source)
    {
        source = source.Trim().TrimEnd('.');
        var match = _quietSources.FirstOrDefault(s => s.Equals(source, StringComparison.OrdinalIgnoreCase))
                    ?? _quietSources.FirstOrDefault(s => s.Contains(source, StringComparison.OrdinalIgnoreCase) || source.Contains(s, StringComparison.OrdinalIgnoreCase))
                    ?? source;
        KeepLoud.Add(match);
        var saved = NeedsYouPreferences.SaveKeepLoud(KeepLoud);
        await RefreshQuietSourcesAsync();
        ShowPaletteResponse($"{match} items will go to Needs you again." +
                            (saved.Succeeded ? "" : " I couldn't save that, so it lasts until Nekomata restarts: see Needs you."));
    }

    private string QuietSourcesSummary() => _quietSources.Count == 0 ? ""
        : $"Quietened (wait for your briefing): {string.Join(", ", _quietSources.OrderBy(s => s))}. Say \"stop quietening <name>\" to bring one back.";
}
