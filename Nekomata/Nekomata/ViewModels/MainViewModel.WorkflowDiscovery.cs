using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Guardian.Commands;
using Nekomata.Core.Guardian.Learning;

namespace Nekomata.UI.ViewModels;

// Workflow discovery (settings: "workflow-discovery"). Replayable commands the user runs himself (not ones a protocol runs)
// are kept for three weeks in command-history.json on this PC: opening apps and windows, reports, briefs, music.
// Notes, replies, tasks, searches and anything else with content in it are never recorded. Once a day, if the same
// 3–5 commands appear in the same order on 3+ days, a decision card offers to save them as a protocol; "not now" or
// "don't suggest this" are remembered, and "suggested routines" shows what was offered, taken up and used since.
public partial class MainViewModel
{
    private sealed class CommandHistoryEntry { public DateTimeOffset At { get; set; } public string Command { get; set; } = ""; }

    private static string CommandHistoryPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nekomata Personal", "command-history.json");
    private static string WorkflowSuggestionsPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nekomata Personal", "workflow-suggestions.json");

    private sealed class WorkflowSuggestionRecord
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset OfferedAt { get; set; }
        public string Outcome { get; set; } = "Offered";   // Offered, Accepted, Declined
    }

    private List<CommandHistoryEntry>? _commandHistory;
    private List<CommandHistoryEntry> CommandHistory => _commandHistory ??= LoadJson<List<CommandHistoryEntry>>(CommandHistoryPath) ?? [];
    private List<WorkflowSuggestionRecord>? _workflowSuggestions;
    private List<WorkflowSuggestionRecord> WorkflowSuggestions => _workflowSuggestions ??= LoadJson<List<WorkflowSuggestionRecord>>(WorkflowSuggestionsPath) ?? [];
    private DateTime _workflowCheckedOn = DateTime.MinValue;

    /// <summary>Commands that can be replayed as a protocol step and carry no personal content.</summary>
    private static readonly HashSet<string> ReplayableIntents = new(StringComparer.Ordinal)
    {
        "Desktop", "OpenEntity", "OpenStartupPages", "DeskReport", "BriefMe", "WhereWereWe", "WhatDidIMiss", "PlanStatus", "WeekAhead",
        "Music", "ServiceHealth", "TeamsCatchUp", "ReadImportantEmails", "AnythingToWorry", "Handoff", "DeskForecast", "StarterAudit",
        "TriageBatch", "BalanceTeam", "StaleTickets", "PromisesToday", "ShowNeglect", "WhatsDue", "Scorecard", "Detective",
    };

    private void RecordCommandForDiscovery(GuardianCommandMatch match, string input)
    {
        if (!FeatureOn("workflow-discovery") || _protocolRunning || s_webCapture is not null) return;
        if (!ReplayableIntents.Contains(match.Intent.ToString())) return;
        if (match.Intent == GuardianCommandIntent.Desktop && match.Argument is "open-recent" or "open-folder" or "recent") return; // about one file
        if (match.Intent == GuardianCommandIntent.Detective && match.Argument is not ("unusual" or "today")) return;
        if (input.Any(char.IsDigit) && match.Intent != GuardianCommandIntent.Desktop) return;                                 // ticket numbers etc.
        CommandHistory.Add(new CommandHistoryEntry { At = DateTimeOffset.Now, Command = WorkflowDiscovery.Normalise(input) });
        CommandHistory.RemoveAll(e => e.At < DateTimeOffset.Now - WorkflowDiscovery.LookBack);
        SaveJson(CommandHistoryPath, CommandHistory);
    }

    private void MaybeSuggestWorkflow(DateTimeOffset now)
    {
        if (!FeatureOn("workflow-discovery") || _workflowCheckedOn == now.Date || now.Hour < 11 || MissionActive || _pendingAutonomy is not null ||
            CalendarEvents.Any(e => !e.IsAllDay && e.Start <= now && e.End > now && e.Attendees.Count > 0)) return;
        _workflowCheckedOn = now.Date;
        var declined = WorkflowSuggestions.Where(s => s.Outcome == "Declined" && s.OfferedAt > now.AddDays(-30)).Select(s => s.Key)
            .Concat(WorkflowSuggestions.Where(s => s.Outcome == "Offered" && s.OfferedAt > now.AddDays(-3)).Select(s => s.Key));
        var protocols = AllProtocols().Select(p => p.Steps);
        var suggestion = WorkflowDiscovery.Suggest(CommandHistory.Select(e => new WorkflowDiscovery.Step(e.At, e.Command)).ToList(), now, protocols, declined);
        if (suggestion is null) return;

        var name = suggestion.Name;
        for (var n = 2; AllProtocols().Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); n++) name = $"{suggestion.Name} {n}";
        var record = new WorkflowSuggestionRecord { Key = suggestion.Key, Name = name, OfferedAt = now };
        WorkflowSuggestions.Add(record);
        SaveJson(WorkflowSuggestionsPath, WorkflowSuggestions);
        var steps = string.Join("; ", suggestion.Steps);
        SetPendingAutonomyAction($"save \"{steps}\" as the {name} protocol", async () =>
        {
            record.Outcome = "Accepted";
            SaveJson(WorkflowSuggestionsPath, WorkflowSuggestions);
            await RecordWorkdayEventAsync(new Nekomata.Models.Guardian.WorkdayEvent
            { EventType = "WorkflowSuggestion", Category = "Learning", Title = name, Narrative = steps, Outcome = "Accepted", Significance = 40 });
            await CreateProtocolAsync(name, steps);
        }, why: suggestion.Why + $" Then \"{name} protocol\" does them all.", ifIgnored: "nothing changes; I won't offer this one again for a few days.");
        RecordDone($"Offered to save a routine: {steps}.");
    }

    /// <summary>When a decision card for a routine is declined, remember it for a month.</summary>
    private void NoteWorkflowDeclined(string description)
    {
        var record = WorkflowSuggestions.LastOrDefault(s => s.Outcome == "Offered" && description.Contains(s.Key.Replace(" ; ", "; "), StringComparison.OrdinalIgnoreCase));
        if (record is null) return;
        record.Outcome = "Declined";
        SaveJson(WorkflowSuggestionsPath, WorkflowSuggestions);
        _ = RecordWorkdayEventAsync(new Nekomata.Models.Guardian.WorkdayEvent
        { EventType = "WorkflowSuggestion", Category = "Learning", Title = record.Name, Narrative = record.Key, Outcome = "Declined", Significance = 30 });
    }

    /// <summary>"Suggested routines": what's been offered, taken up, and how often the accepted ones have been run since.</summary>
    private async Task SuggestedRoutinesAsync()
    {
        if (WorkflowSuggestions.Count == 0)
        {
            ShowPaletteResponse($"No routines suggested yet. I've noted {CommandHistory.Count} command{(CommandHistory.Count == 1 ? "" : "s")} in the last three weeks; " +
                                "when the same few appear in the same order on three days, I'll offer to save them.");
            return;
        }
        var events = await SafeAsync(() => _services.GetRequiredService<Nekomata.Data.Repositories.IWorkdayEventRepository>()
            .GetBetweenAsync(DateTimeOffset.Now.AddDays(-90), DateTimeOffset.Now, 3000), new List<Nekomata.Models.Guardian.WorkdayEvent>());
        var lines = WorkflowSuggestions.OrderByDescending(s => s.OfferedAt).Take(10).Select(s =>
        {
            var runs = events.Count(e => e.EventType == "ProtocolRun" && e.Title.StartsWith(s.Name, StringComparison.OrdinalIgnoreCase) && e.OccurredAt > s.OfferedAt);
            return $"• {s.OfferedAt.LocalDateTime:ddd d MMM} · {s.Name}: {s.Key.Replace(" ; ", "; ")} · {s.Outcome.ToLowerInvariant()}" +
                   (s.Outcome == "Accepted" ? $" · run {runs} time{(runs == 1 ? "" : "s")} since" : "");
        });
        var accepted = WorkflowSuggestions.Count(s => s.Outcome == "Accepted");
        ShowPaletteResponse($"SUGGESTED ROUTINES · {accepted} of {WorkflowSuggestions.Count} taken up\n\n{string.Join("\n", lines)}\n\n" +
                            "\"Delete protocol <name>\" removes one; \"workflow discovery\" can be switched off in Settings.");
    }
}
