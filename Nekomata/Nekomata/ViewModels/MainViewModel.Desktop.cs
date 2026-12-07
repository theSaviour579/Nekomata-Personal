using Nekomata.Core.Guardian.Desktop;
using Nekomata.UI.Services;

namespace Nekomata.UI.ViewModels;

// Guardian Desktop Control (settings: "desktop-control"). Typed or spoken: "open Visual Studio", "launch Teams",
// "bring Outlook to the front", "switch to Teams", "put Teams on the right and Visual Studio on the left",
// "turn the volume down", "PC volume 30", "mute", "find the budget spreadsheet I was working on yesterday",
// "open file 2", "open the folder containing this file". Each is a fixed, non-destructive operation (see
// DesktopControl); nothing is closed, deleted or changed, so none needs a go-ahead. Every reply says exactly what
// happened or why it didn't. Spotify's own volume stays with "volume up" / "turn the music down".
public partial class MainViewModel
{
    private IReadOnlyList<DesktopControl.RecentItem> _recentResults = [];
    private DesktopControl.RecentItem? _lastOpenedRecent;

    private async Task DesktopAsync(string operation, string detail, int number, string original)
    {
        if (!FeatureOn("desktop-control"))
        {
            ShowPaletteResponse("Desktop control is switched off in Settings.");
            return;
        }
        try
        {
            switch (operation)
            {
                case DesktopCommands.OpenApp:
                    if (!TryLaunchApp(detail)) await FallBackToGuardianAsync(original);
                    return;

                case DesktopCommands.Focus:
                {
                    var window = await Task.Run(() => DesktopControl.FindWindow(detail));
                    if (window is not null)
                    {
                        DesktopControl.BringToFront(window);
                        ShowPaletteResponse($"Brought {DescribeWindow(window)} to the front.");
                        return;
                    }
                    var launched = DesktopControl.Launch(detail);
                    ShowPaletteResponse(launched is null ? $"{Capitalise(detail)} isn't open, and I can't find it among your installed apps."
                                                         : $"{launched} wasn't open, so I've started it.");
                    return;
                }

                case DesktopCommands.Arrange:
                {
                    var parts = detail.Split('|', StringSplitOptions.RemoveEmptyEntries);
                    var done = new List<string>();
                    var problems = new List<string>();
                    foreach (var part in parts)
                    {
                        var side = part[..part.IndexOf(':')];
                        var app = part[(part.IndexOf(':') + 1)..];
                        // Just started (as in a protocol: "open teams; put teams on the right"): give it a few seconds to appear.
                        var window = await Task.Run(() => DesktopControl.FindWindow(app));
                        for (var wait = 0; window is null && wait < 15; wait++)
                        {
                            await Task.Delay(1000);
                            window = await Task.Run(() => DesktopControl.FindWindow(app));
                        }
                        if (window is null) { problems.Add($"{Capitalise(app)} isn't open"); continue; }
                        DesktopControl.Snap(window, left: side == "left");
                        done.Add($"{DescribeWindow(window)} on the {side}");
                    }
                    ShowPaletteResponse(done.Count == 0 ? string.Join("; ", problems) + "." :
                        $"Done: {string.Join(", ", done)}." + (problems.Count > 0 ? $" {string.Join("; ", problems)}." : ""));
                    return;
                }

                case DesktopCommands.Volume:
                {
                    var (percent, muted) = DesktopControl.Volume(detail);
                    ShowPaletteResponse(muted ? "PC sound muted." : $"PC volume {percent}%.");
                    return;
                }

                case DesktopCommands.Recent:
                {
                    var bits = detail.Split('|');
                    var (words, extensions) = DesktopCommands.DescribeFile(bits[0]);
                    var range = DesktopCommands.When(bits.Length > 1 ? bits[1] : "", DateTime.Now);
                    var items = (await Task.Run(DesktopControl.RecentDocuments))
                        .Where(r => range is null || (r.Used >= range.Value.From && r.Used < range.Value.To))
                        .Where(r => extensions.Count == 0 || extensions.Contains(System.IO.Path.GetExtension(r.Name).TrimStart('.').ToLowerInvariant()))
                        .Where(r => words.All(w => r.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))
                        .Take(8).ToList();
                    _recentResults = items;
                    var when = bits.Length > 1 && bits[1].Length > 0 ? $" {bits[1]}" : "";
                    if (items.Count == 0) { ShowPaletteResponse($"Nothing like that in your recent documents{when}."); return; }
                    if (items.Count == 1 && words.Count > 0)
                    {
                        DesktopControl.OpenRecent(items[0]);
                        _lastOpenedRecent = items[0];
                        PushDocumentSubject(items[0]);
                        ShowPaletteResponse($"Opened {items[0].Name} (last used {items[0].Used:ddd HH:mm}).");
                        return;
                    }
                    ShowPaletteResponse($"RECENT DOCUMENTS{when.ToUpperInvariant()}\n\n" +
                        string.Join("\n", items.Select((r, i) => $"{i + 1}. {r.Name} · {r.Used:ddd d MMM HH:mm}")) +
                        "\n\nSay \"open file 2\" to open one, or \"open the folder containing this file\" afterwards.");
                    return;
                }

                case DesktopCommands.OpenRecent:
                {
                    if (number < 1 || number > _recentResults.Count) { ShowPaletteResponse("There's no list to pick from. Ask for your recent documents first."); return; }
                    var item = _recentResults[number - 1];
                    DesktopControl.OpenRecent(item);
                    _lastOpenedRecent = item;
                    PushDocumentSubject(item);
                    ShowPaletteResponse($"Opened {item.Name}.");
                    return;
                }

                case DesktopCommands.OpenFolder:
                {
                    // "This file": the window the user was in before Nekomata, matched to a recent document; else the last one opened here.
                    var (_, title) = ScreenContextService.Describe(_lastExternalWindow);
                    var recent = await Task.Run(DesktopControl.RecentDocuments);
                    var item = recent.FirstOrDefault(r => title.Length > 0 && title.Contains(System.IO.Path.GetFileNameWithoutExtension(r.Name), StringComparison.OrdinalIgnoreCase))
                               ?? _lastOpenedRecent;
                    var path = item is null ? null : await Task.Run(() => DesktopControl.TargetOf(item));
                    if (path is null || !DesktopControl.ShowInExplorer(path))
                    {
                        ShowPaletteResponse("I can't tell which file you mean. It has to be one Windows lists as recently used; try \"recent documents\" first.");
                        return;
                    }
                    ShowPaletteResponse($"Opened the folder containing {System.IO.Path.GetFileName(path)}.");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            ShowPaletteResponse($"That didn't work: {ex.GetBaseException().Message}");
        }
    }

    /// <summary>"Open Visual Studio": true when it was an installed app and it's been started (or brought forward).</summary>
    private bool TryLaunchApp(string spoken)
    {
        if (!FeatureOn("desktop-control") || string.IsNullOrWhiteSpace(spoken)) return false;
        // Already open: bring it forward rather than starting a second copy.
        var open = DesktopControl.FindWindow(spoken);
        if (open is not null && AppMatcher.Best(spoken, DesktopControl.InstalledApps().Keys) is not null)
        {
            DesktopControl.BringToFront(open);
            ShowPaletteResponse($"{DescribeWindow(open)} was already open; brought it to the front.");
            return true;
        }
        var name = DesktopControl.Launch(spoken);
        if (name is null) return false;
        ShowPaletteResponse($"Starting {name}.");
        return true;
    }

    private void PushDocumentSubject(DesktopControl.RecentItem item) =>
        PushSubject(Nekomata.Core.Guardian.Context.Subject.Create(Nekomata.Core.Guardian.Context.SubjectKind.Document, $"doc:{item.Name}",
            item.Name, $"last used {item.Used:ddd d MMM HH:mm}", DateTimeOffset.Now, "recent documents"));

    private static string DescribeWindow(DesktopControl.AppWindow w)
    {
        var title = w.Title.Length > 50 ? w.Title[..50].TrimEnd() + "…" : w.Title;
        return title;
    }
}
