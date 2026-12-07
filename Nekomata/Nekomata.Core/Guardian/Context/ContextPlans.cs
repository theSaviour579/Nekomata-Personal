namespace Nekomata.Core.Guardian.Context;

/// <summary>
/// Turning a subject into something to do: the steps for "get everything ready to investigate it" (ordinary Guardian
/// commands, run only after you say yes to the card that lists them) and the task for "I'll do it tomorrow". The
/// description shown on the card is built from the same steps that run, so "yes" can only approve what's listed.
/// Pure, so it's tested.
/// </summary>
public static class ContextPlans
{
    /// <param name="investigateSteps">your own "investigate" protocol, if you have one (apps to open, side by side…).</param>
    public static IReadOnlyList<string> Investigate(Subject s, IReadOnlyList<string>? investigateSteps = null)
    {
        var steps = new List<string>();
        switch (s.Kind)
        {
            case SubjectKind.Task or SubjectKind.Mission:
                steps.Add($"start {s.Label}");
                break;
        }
        steps.Add("have we had this before");
        foreach (var step in investigateSteps ?? []) if (!steps.Contains(step, StringComparer.OrdinalIgnoreCase)) steps.Add(step);
        return steps;
    }

    /// <summary>What each step does, in plain words, for the card.</summary>
    public static string Explain(string step) => step switch
    {
        _ when step.StartsWith("start ", StringComparison.OrdinalIgnoreCase) => $"start a focus session on {step[6..]}",
        "have we had this before" => "search mail, Teams and notes for anything like it",
        _ => step
    };

    public sealed record DeferredTask(string Title, string Description, DateTime Due);

    public static DeferredTask Defer(Subject s, DateTime due, DateTimeOffset now)
    {
        var title = s.Kind switch
        {
            SubjectKind.Ticket => $"Investigate #{s.TicketId}: {s.Label}",
            SubjectKind.Screen => $"Follow up: {s.Label}",
            SubjectKind.HistoryQuery => $"Look into: {s.Label}",
            SubjectKind.Document => $"Finish {s.Label}",
            _ => s.Label
        };
        if (title.Length > 90) title = title[..89].TrimEnd() + "…";
        var description =
            $"Deferred on {now:ddd d MMM HH:mm} from Guardian (\"I'll do it {(due.Date == now.Date.AddDays(1) ? "tomorrow" : $"on {due:dddd}")}\").\n" +
            $"What it was: {s.Describe()}.\n" +
            (s.Summary.Length > 0 ? $"Where it had got to: {s.Summary}\n" : "") +
            (s.Keywords.Count > 0 ? $"Search words: {string.Join(", ", s.Keywords)}\n" : "") +
            (s.TicketId is { } id ? $"Reference: #{id}.\n" : "") +
            "Say \"get everything ready to investigate it\" after starting this task to pick it up again.";
        return new(title, description, due);
    }
}
