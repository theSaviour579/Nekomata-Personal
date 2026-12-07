using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Guardian;
using Nekomata.Core.Guardian.Detective;
using Nekomata.Integrations.MicrosoftGraph.Mail;

namespace Nekomata.UI.ViewModels;

// The escalation radar (settings: "escalation-radar"). Every half hour in working hours, from email and Teams messages
// Guardian already reads: anyone chasing the same thing repeatedly, sounding frustrated or talking about escalating.
// One Needs-you item per person per day with the evidence; opening it drafts a calm reply to their latest email (Outlook
// Drafts, never sent). "Ignore Kev on the radar" leaves someone out. "Who's getting frustrated?" runs it now. Read-only;
// nothing leaves the PC.
public partial class MainViewModel
{
    private DateTimeOffset _escalationCheckedAt = DateTimeOffset.MinValue;
    private bool _escalationBusy;

    private async Task MaybeEscalationRadarAsync(DateTimeOffset now)
    {
        if (!FeatureOn("escalation-radar") || _escalationBusy || OffHoursActive || now - _escalationCheckedAt < TimeSpan.FromMinutes(30)) return;
        _escalationCheckedAt = now;
        await EscalationRadarAsync(onDemand: false);
    }

    private async Task EscalationRadarAsync(bool onDemand = true)
    {
        if (_escalationBusy) return;
        _escalationBusy = true;
        try
        {
            var now = DateTimeOffset.Now;
            var email = _services.GetRequiredService<IEmailService>();
            var me = await SafeAsync(() => email.GetMailboxAddressAsync(), "");
            var inbox = await SafeAsync(() => email.GetRecentInboxAsync(150), (IReadOnlyList<EmailMessage>)Array.Empty<EmailMessage>());
            var messages = inbox
                .Where(m => m.ReceivedAt >= now - EscalationRadar.Window && !m.SenderAddress.Equals(me, StringComparison.OrdinalIgnoreCase) &&
                            !InboxTriageText.IsLikelyNoise(m.SenderAddress, m.SenderName, m.Subject))
                .Select(m => new EscalationRadar.Message(m.SenderName, m.SenderAddress, m.ReceivedAt, m.Subject, m.BodyPreview, "email"))
                // Teams: the sender's own words only, never the AI summary (single-sender chats; see TeamsUpdate.Said).
                .Concat(TeamsUpdates.Where(u => u.At >= now - EscalationRadar.Window && !u.Dismissed && u.Sender.Length > 0 && u.Said.Length > 0)
                    .Select(u => new EscalationRadar.Message(u.Sender, "", u.At, u.OneToOne ? $"Teams chat with {u.Sender}" : u.ChatName, u.Said, "Teams")))
                .ToList();
            var ignore = Prefs.EscalationIgnore.Distinct().ToList();
            var flags = EscalationRadar.Assess(messages, now, ignore);

            // Unasked, only operational flags (talk of escalating) are raised unless frustration alerts are switched on.
            // The rest are kept as evidence the same way a suppressed interruption is: name, score and the kinds of
            // signal, never the message text.
            var raise = onDemand ? flags : EscalationRadar.Proactive(flags, FeatureOn("frustration-alerts"));
            foreach (var f in flags)
            {
                var key = $"escalation:{(f.Address.Length > 0 ? f.Address : f.Person).ToLowerInvariant()}:{now:yyyyMMdd}";
                if (raise.Contains(f))
                    RaiseAttention(key, "Escalation radar", "Warning",
                        f.Title, f.Detail + "\n\nOpen to draft a calm reply (saved to Drafts, never sent).", "escalation", f.Person);
                else if (_suppressedInterruptionKeys.Add(key))
                    _ = RecordWorkdayEventAsync(new Nekomata.Models.Guardian.WorkdayEvent
                    {
                        EventType = "InterruptionSuppressed", Category = "Escalation radar", Title = f.Title,
                        Narrative = "Not raised: frustration alerts are off.", ExternalId = key, Outcome = "Suppressed", Significance = 20,
                        Metadata = System.Text.Json.JsonSerializer.Serialize(new { f.Score, Signals = EscalationRadar.EvidenceKinds(f) })
                    });
            }
            if (onDemand)
                ShowPaletteResponse(flags.Count == 0
                    ? "Nobody looks frustrated: no repeated chasing, sharp tone or talk of escalating in the last five days."
                    : "ESCALATION RADAR\n\n" + string.Join("\n\n", flags.Select(f => $"{f.Person}\n{f.Detail}")) +
                      "\n\nEach is in Needs you; open one to draft a reply. \"Ignore <name> on the radar\" if someone shouldn't be here.");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Escalation radar failed safely: {ex.Message}");
            if (onDemand) await RespondAndSpeakAsync("I couldn't check just now.");
        }
        finally { _escalationBusy = false; }
    }

    /// <summary>The radar's commands ("who's getting frustrated?", "ignore Kev on the radar").</summary>
    private async Task DetectiveAsync(string operation, string original)
    {
        if (operation == "radar") { await EscalationRadarAsync(); return; }
        if (operation == "radar-ignore") IgnoreOnRadar(original);
    }

    private void IgnoreOnRadar(string person)
    {
        person = person.Trim();
        if (person.Length < 2) return;
        if (!Prefs.EscalationIgnore.Contains(person, StringComparer.OrdinalIgnoreCase)) Prefs.EscalationIgnore.Add(person);
        SaveJson(GuardianPreferencesPath, Prefs);
        foreach (var item in AttentionItems.Where(a => a.IsActive && a.ActionKind == "escalation" && a.ContextId.Contains(person, StringComparison.OrdinalIgnoreCase)).ToList())
            ResolveAttention(item.Key);
        ShowPaletteResponse($"{person} won't be flagged on the escalation radar.");
    }
}
