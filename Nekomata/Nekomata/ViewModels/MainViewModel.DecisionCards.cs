using System.IO;
using Nekomata.UI.Windows;

namespace Nekomata.UI.ViewModels;

// Decision cards: whenever Guardian wants to do something that needs a go-ahead, a card in the corner says what, why,
// and what happens if the user ignores it, with "Yes, do it" / "Not now" and, for things Guardian thought of on its own,
// "Don't suggest this". The last one stops that kind of suggestion (keyed by where in Guardian it came from); things he
// asks for himself are never blocked. "Start suggesting again" clears the list. Typing "do it" still works. No new
// freedom: every card still waits for him, and declined cards are counted on the scorecard.
public partial class MainViewModel
{
    private sealed record DecisionCardInfo(string Kind, string Why, string IfIgnored, bool Unprompted);
    private DecisionCardInfo? _pendingCard;
    private GuardianCardWindow? _decisionWindow;
    private HashSet<string>? _neverSuggest;

    // never-suggest.json is read and written through NeedsYouPreferences (A1.1); kinds are case-sensitive, as before.
    private HashSet<string> NeverSuggest => _neverSuggest ??= NeedsYouPreferences.LoadNeverSuggest().Values;

    private static readonly Dictionary<string, string> KindNames = new(StringComparer.Ordinal)
    {
        ["ReplanAsync"] = "rearranging your focus blocks",
        ["ShowNeglectAsync"] = "offers about neglected work", ["RunNeglectOfferAsync"] = "offers about neglected work",
        ["TurnPromisesIntoTasksAsync"] = "tasks from email promises",
        ["OfferHandOver"] = "handing work to the team", ["OfferKeep"] = "taking work back",
    };

    private string KindName(string kind) => KindNames.TryGetValue(kind, out var name) ? name : "this kind of suggestion";

    /// <returns>False when the user has said not to suggest this kind (and it wasn't something he just asked for).</returns>
    private bool PrepareDecisionCard(string description, string kind, string? why, string? ifIgnored)
    {
        var unprompted = !IsSpeechSolicited();
        if (unprompted && NeverSuggest.Contains(kind))
        {
            Think($"Didn't suggest {description}: you asked me to stop suggesting {KindName(kind)}");
            return false;
        }
        _pendingCard = new(kind, why ?? "", ifIgnored ?? "", unprompted);
        return true;
    }

    private void ShowDecisionCard(string description)
    {
        if (_pendingCard is not { } card || !FeatureOn("decision-cards")) return;
        try
        {
            _decisionWindow?.Close();
            var expires = DateTimeOffset.Now + PendingAutonomyLifetime;
            object? shown = _pendingAutonomy; // this card approves this proposal and no other
            var buttons = new List<(string, Action)>
            {
                ("Yes, do it", () => { if (shown is not null) _ = ConfirmPendingAutonomyAsync("do it", shown); }),
                ("Not now", () => DeclinePendingDecision(never: false)),
            };
            if (card.Unprompted) buttons.Add(("Don't suggest this", () => DeclinePendingDecision(never: true)));
            _decisionWindow = new GuardianCardWindow("GUARDIAN · NEEDS YOUR GO-AHEAD", Capitalise(description) + "?",
                new[]
                {
                    ("Why:", card.Why.Length > 0 ? card.Why : card.Unprompted ? "I spotted it and can do it now." : "You asked for it."),
                    ("If you ignore it:", card.IfIgnored.Length > 0 ? card.IfIgnored : $"nothing happens; the offer lapses at {expires.LocalDateTime:HH:mm}."),
                }, buttons, PendingAutonomyLifetime);
            _decisionWindow.Closed += (_, _) => _decisionWindow = null;
            _decisionWindow.Show();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Decision card failed safely: {ex.Message}"); }
    }

    private void DeclinePendingDecision(bool never)
    {
        if (_pendingAutonomy is not { } pending) return;
        var card = _pendingCard;
        NoteWorkflowDeclined(pending.Description);
        _pendingAutonomy = null;
        _pendingCard = null;
        _ = RecordWorkdayEventAsync(new Nekomata.Models.Guardian.WorkdayEvent
        {
            EventType = "DecisionDeclined", Category = "Guardian", Title = never ? "Don't suggest this" : "Not now",
            Narrative = pending.Description, Outcome = never ? "Never" : "NotNow", ExternalId = card?.Kind ?? "", Significance = 45
        });
        if (never && card is not null)
        {
            NeverSuggest.Add(card.Kind);
            var saved = NeedsYouPreferences.SaveNeverSuggest(NeverSuggest);
            ShowPaletteResponse($"I won't suggest {KindName(card.Kind)} on my own any more. Say \"start suggesting again\" to undo." +
                                (saved.Succeeded ? "" : " I couldn't save that, so it lasts until Nekomata restarts: see Needs you."));
        }
        RefreshHomeNeeds();
    }

    private void CloseDecisionCard()
    {
        _pendingCard = null;
        _decisionWindow?.Close();
    }

    private void ResetNeverSuggest()
    {
        var count = NeverSuggest.Count;
        NeverSuggest.Clear();
        NeedsYouPreferences.SaveNeverSuggest([]);
        ShowPaletteResponse(count == 0 ? "Nothing was switched off." : $"Done: I'll make all {count} kind{(count == 1 ? "" : "s")} of suggestion again.");
    }
}
