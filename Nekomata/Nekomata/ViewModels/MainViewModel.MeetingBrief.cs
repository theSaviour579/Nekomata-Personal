using System.IO;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Guardian.Anticipation;
using Nekomata.Core.Guardian.OpenLoops;
using Nekomata.Data.Repositories;
using Nekomata.Integrations.MicrosoftGraph.Mail;
using Nekomata.Integrations.MicrosoftGraph.Models;

namespace Nekomata.UI.ViewModels;
public partial class MainViewModel
{
    private sealed class MeetingBriefSnapshot
    {
        public string MeetingId { get; set; } = "";
        public DateTimeOffset Start { get; set; }
        public Dictionary<string,string> Evidence { get; set; } = [];
    }
    private async Task<(List<string> Lines, List<MeetingBriefSource> Sources)> GatherMeetingBriefAsync(CalendarEvent meeting)
    {
        var lines = new List<string>();
        var sources = new List<MeetingBriefSource>();
        var evidence = new Dictionary<string,string>();
        // What led to the meeting: Teams messages and emails with the attendees themselves (last three days). Attendees
        // arrive as "Name <address>" and are parsed; matching on the raw string matched nothing.
        var emailService = _services.GetRequiredService<IEmailService>();
        var me = await SafeAsync(() => emailService.GetMailboxAddressAsync(), "");
        var attendees = meeting.Attendees.Select(MeetingAttendee.Parse).Where(a => !a.IsSameAs(me) && !IsSelf(a.Name, me)).ToList();
        var addresses = attendees.Where(a => a.Address.Length > 0).Select(a => a.Address.ToLowerInvariant()).ToHashSet();
        var nameSets = attendees.Where(a => a.Name.Length > 0).Select(a => SignificantWords(a.Name)).Where(w => w.Count >= 2).ToList();
        bool IsAttendee(string address, string name) =>
            addresses.Contains((address ?? "").Trim().ToLowerInvariant()) || nameSets.Any(set => set.All(SignificantWords(name ?? "").Contains));
        bool InvolvesAttendee(EmailMessage m) =>
            IsAttendee(m.SenderAddress, m.SenderName) || m.ToRecipientAddresses.Any(a => IsAttendee(a, ""));
        var since = DateTimeOffset.Now.AddDays(-3);
        var contact = new List<(DateTimeOffset At, string Line)>();
        var chats = _teamsMessages.Where(m => !m.IsFromCurrentUser && m.CreatedAt >= since && IsAttendee("", m.Sender)).Select(m => m.ChatId).ToHashSet();
        foreach (var m in _teamsMessages.Where(m => chats.Contains(m.ChatId) && m.CreatedAt >= since).OrderByDescending(m => m.CreatedAt).Take(8))
        {
            var who = m.IsFromCurrentUser ? "You" : PersonFirstName(m.Sender);
            var body = TeamsPlainText(m.Body);
            sources.Add(new() { Title = $"Teams · {who} · {m.CreatedAt.LocalDateTime:ddd HH:mm}", Content = $"{(m.IsFromCurrentUser ? "You" : m.Sender)} · {m.CreatedAt.LocalDateTime:ddd dd MMM HH:mm}\n\n{body}" });
            evidence[$"teams:{m.Id}"] = $"Teams · {who} · {m.CreatedAt.LocalDateTime:g}";
            contact.Add((m.CreatedAt, $"• Teams · {who} · {m.CreatedAt.LocalDateTime:ddd HH:mm}: \"{Trim(body, 90)}\""));
        }
        var inbox = await SafeAsync<IReadOnlyList<EmailMessage>>(() => emailService.GetRecentInboxAsync(100), Array.Empty<EmailMessage>());
        var sent = await SafeAsync<IReadOnlyList<EmailMessage>>(() => emailService.GetRecentSentMessagesAsync(60), Array.Empty<EmailMessage>());
        var contactEmailIds = new HashSet<string>();
        foreach (var m in inbox.Concat(sent).Where(m => m.ReceivedAt >= since && InvolvesAttendee(m)).DistinctBy(m => m.Id).OrderByDescending(m => m.ReceivedAt).Take(5))
        {
            contactEmailIds.Add(m.Id);
            var fromMe = IsSelf(m.SenderAddress, me) || m.SenderAddress.Equals(me, StringComparison.OrdinalIgnoreCase);
            var who = fromMe ? "You emailed them" : $"{PersonFirstName(m.SenderName)} emailed";
            sources.Add(new() { Title = $"Email · {m.Subject}", Content = $"{m.Subject}\nFrom: {m.SenderAddress}\nTo: {string.Join(", ", m.ToRecipientAddresses)}\nDate: {m.ReceivedAt.LocalDateTime:g}\n\n{m.BodyPreview}" });
            evidence[$"email:{m.Id}"] = $"Email: {m.Subject} · {m.ReceivedAt.LocalDateTime:g} · {m.SenderAddress}";
            contact.Add((m.ReceivedAt, $"• {who} · {m.ReceivedAt.LocalDateTime:ddd HH:mm}: \"{Trim(m.Subject, 80)}\""));
        }
        lines.Add("RECENT CONTACT WITH THE ATTENDEES (LAST 3 DAYS)\n" + (contact.Count == 0
            ? "No Teams messages or emails with the attendees in the last three days."
            : string.Join("\n", contact.OrderByDescending(c => c.At).Select(c => c.Line))));

        var linkedTaskIds = new HashSet<long>();
        try
        {
            var loops = await _services.GetRequiredService<IGuardianOpenLoopRepository>().GetOpenAsync().WaitAsync(TimeSpan.FromSeconds(8));
            var linked = loops.Where(x => x.CalendarEventId == meeting.Id).Take(8).ToList();
            foreach (var loop in linked)
            {
                if (loop.TaskId is { } taskId) linkedTaskIds.Add(taskId);
                var text = $"{loop.Title} · {loop.Type}\nOwner/waiting on: {loop.WaitingOn}\nDue: {(loop.DueAt is { } due ? due.LocalDateTime.ToString("ddd dd MMM HH:mm") : "not recorded")}\n{loop.Detail}";
                evidence[$"loop:{loop.Id}"] = text;
                sources.Add(new() { Title = "Linked commitment · " + loop.Title, Content = text });
            }
            lines.Add("LINKED COMMITMENTS / DECISIONS\n" + (linked.Count == 0 ? "No explicitly linked open commitments found in the available records." : string.Join("\n", linked.Select(x => $"• {x.Title} · {x.Type} · {x.WaitingOn}"))));
            lines.Add("SUGGESTED AGENDA\n1. Agree today's intended outcome.\n" +
                string.Join("\n", linked.Take(4).Select((x,i) => $"{i+2}. Review ‘{x.Title}’: confirm status, owner and next date.")) +
                "\nClose: record decisions, owners and dates in meeting notes. This is a proposed agenda, not an extracted agreement.");
        }
        catch (Exception ex) { lines.Add("Commitments unavailable: " + ex.Message); }
        var tasks = Workspace.Tasks.Where(x => linkedTaskIds.Contains(x.Id)).Take(8).ToList();
        lines.Add("LINKED OBJECTIVES\n" + (tasks.Count == 0 ? "No explicit objective links found." : string.Join("\n", tasks.Select(x => $"• {x.Title} · {x.Status} · {x.BlockingReason}"))));
        foreach (var task in tasks) evidence[$"task:{task.Id}"] = $"{task.Title} · {task.Status} · {task.BlockingReason}";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            // Subject matches only count if an attendee is on them: a subject like "MyD - Accounts" otherwise finds unrelated mail.
            var emails = (await emailService.SearchInboxAndSentAsync(meeting.Subject, timeout.Token))
                .Where(e => InvolvesAttendee(e) && !contactEmailIds.Contains(e.Id)).ToList();
            foreach (var email in emails.OrderByDescending(x => x.ReceivedAt).Take(5))
            {
                var text = $"{email.Subject}\nFrom: {email.SenderAddress}\nTo: {string.Join(", ", email.ToRecipientAddresses)}\nDate: {email.ReceivedAt.LocalDateTime:g}\nMessage ID: {email.Id}\n\n{email.BodyPreview}";
                sources.Add(new() { Title = "Possible email context · " + email.Subject, Content = text });
                evidence[$"email:{email.Id}"] = $"Possible email: {email.Subject} · {email.ReceivedAt.LocalDateTime:g} · {email.SenderAddress}";
            }
            lines.Add(emails.Count == 0 ? "EMAIL EVIDENCE\nNo other emails with the attendees match the meeting subject." : "EMAIL EVIDENCE\nSubject-search candidates are available below. These are possible context, not confirmed meeting links.");
        }
        catch (Exception ex) { lines.Add("Email context unavailable: " + ex.Message); }
        var folder = Path.Combine(DataFolder, "meeting-briefs");
        var path = Path.Combine(folder, MeetingBriefEvidence.Signature(meeting.Subject, meeting.Attendees) + ".json");
        try
        {
            var previous = File.Exists(path) ? JsonSerializer.Deserialize<MeetingBriefSnapshot>(File.ReadAllText(path)) : null;
            if (previous != null && previous.Start < meeting.Start)
            {
                var changes = MeetingBriefEvidence.Changes(previous.Evidence, evidence);
                lines.Add($"SINCE THE MATCHING BRIEF FOR {previous.Start.LocalDateTime:ddd dd MMM}\nSame subject and attendee list—not a verified recurring-meeting link.\n" +
                    (changes.Count == 0 ? "No changes detected in the evidence retrieved. Missing records are not evidence of completion." : string.Join("\n", changes.Take(6))));
            }
            else lines.Add("PREVIOUS MEETING CONTEXT\nNo earlier matching brief available. No previous outcomes have been inferred.");
            if (meeting.Start > DateTimeOffset.Now && (previous == null || previous.Start < meeting.Start))
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new MeetingBriefSnapshot { MeetingId = meeting.Id, Start = meeting.Start, Evidence = evidence }));
                File.Move(path + ".tmp", path, true);
            }
        }
        catch (Exception ex) { lines.Add("Brief history unavailable: " + ex.Message); }
        return (lines,sources);
    }

    private static string TeamsPlainText(string? html) =>
        System.Text.RegularExpressions.Regex.Replace(System.Net.WebUtility.HtmlDecode(
            System.Text.RegularExpressions.Regex.Replace(html ?? "", "<[^>]+>", " ")), @"\s+", " ").Trim();
}
