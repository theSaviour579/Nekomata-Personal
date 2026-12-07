namespace Nekomata.Core.Planning;

/// <summary>
/// Whether a "G:" email that claims to be from the user really was sent by his mailbox. The From line of an email can be
/// forged, so it isn't enough on its own: a genuine note to himself also sits in his Sent Items, in the same conversation,
/// with the same subject, sent just before it arrived. Without that copy the email is not acted on (no task, fact or
/// answer), and Guardian says so instead. Teams self-chat, To Do and the quick note box come through the user's own signed-in
/// account and need no such check. Pure, so it's tested.
/// </summary>
public static class CaptureTrust
{
    /// <summary>How long before arrival the Sent Items copy may have been sent (mail can sit in the outbox).</summary>
    public static readonly TimeSpan SentBefore = TimeSpan.FromMinutes(30);

    /// <summary>How long after arrival the Sent Items timestamp may be (clock differences between servers).</summary>
    public static readonly TimeSpan SentAfter = TimeSpan.FromMinutes(2);

    public sealed record SentCopy(string ConversationId, string Subject, DateTimeOffset SentAt);

    /// <summary>True when one of <paramref name="sentItems"/> is the Sent Items copy of this inbox message.</summary>
    public static bool IsSelfSent(string conversationId, string subject, DateTimeOffset receivedAt, IEnumerable<SentCopy> sentItems)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        var wanted = Normalise(subject);
        return sentItems.Any(s =>
            string.Equals(s.ConversationId, conversationId, StringComparison.Ordinal) &&
            string.Equals(Normalise(s.Subject), wanted, StringComparison.OrdinalIgnoreCase) &&
            s.SentAt >= receivedAt - SentBefore && s.SentAt <= receivedAt + SentAfter);
    }

    private static string Normalise(string? subject) => string.Join(' ', (subject ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
