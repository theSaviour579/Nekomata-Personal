using Microsoft.Extensions.DependencyInjection;
using Nekomata.AI.Models.Actions;
using Nekomata.Core.Guardian;
using Nekomata.Core.Guardian.Context;
using Nekomata.UI.Services;

namespace Nekomata.UI.ViewModels;

// The context thread (extends the "last surfaced entity" in MainViewModel.ConversationContext.cs; "why?" still uses
// that). Features that show you something push it as the current subject: "This" (what the window was about),
// a history question, a focus session started, a document opened, an attention item or
// recommendation surfaced. Follow-ups then mean that subject:
//   "what am I working on?"                 facts (focus session, calendar) apart from guesses (window, recent subjects)
//   "have we had this before?"              history search for the subject, not the literal words
//   "find the documentation for this"       KB articles matching it, else how we fixed it before
//   "get everything ready to investigate it" a plan of ordinary commands on a card; runs only on "yes"
//   "actually, I'll do it tomorrow"         a task carrying the subject, on a card; created only on "yes"
// Subjects live in memory only (never saved, never sent to the web host), for 20 minutes, and hold a short summary,
// never raw window or mail text. Ambiguous, expired or changed-window references are asked about, not guessed.
public partial class MainViewModel
{
    private readonly ContextThread _contextThread = new();
    private Subject? _pinnedSubject;                    // while an investigation plan runs, "this" stays put
    private string _externalWindowTitle = "";
    private DateTimeOffset? _externalWindowChangedAt;

    private void PushSubject(Subject subject)
    {
        if (_pinnedSubject is not null && subject.Key != _pinnedSubject.Key) return;
        _contextThread.Push(subject);
    }

    /// <summary>Called from the foreground poll: notices when you move to a different window.</summary>
    private void NoteExternalWindow(IntPtr hwnd)
    {
        var (_, title) = ScreenContextService.Describe(hwnd);
        if (title.Length == 0 || title == _externalWindowTitle) return;
        _externalWindowTitle = title;
        _externalWindowChangedAt = DateTimeOffset.Now;
    }

    private Resolution ResolveSubject(string text) =>
        _pinnedSubject is { } pinned ? new Resolution(pinned, null)
            : _contextThread.Resolve(text, DateTimeOffset.Now, _externalWindowTitle, _externalWindowChangedAt);

    private async Task ContextFollowUpAsync(string operation, string detail, string original)
    {
        switch (operation)
        {
            case ContextCommands.WorkingOn:
                WhatAmIWorkingOn();
                return;
            case ContextCommands.SeenBefore:
            {
                var subject = await SubjectOrCurrentWindowAsync(detail);
                if (subject is null) return;
                await AskHistoryAsync(SeenBeforeQuestion(subject), pushSubject: false);
                return;
            }
            case ContextCommands.Docs:
            {
                var subject = await SubjectOrCurrentWindowAsync(detail);
                if (subject is null) return;
                    await AskHistoryAsync($"how did we fix {SubjectWords(subject)} before", pushSubject: false);
                return;
            }
            case ContextCommands.Prepare:
            {
                var resolution = ResolveSubject(detail);
                if (!resolution.Resolved) { await RespondAndSpeakAsync(resolution.Question!); return; }
                var subject = resolution.Subject!;
                var own = Nekomata.Core.Guardian.Protocols.Find("investigate", CustomProtocols)?.Steps;
                var steps = ContextPlans.Investigate(subject, own);
                var plan = string.Join("; ", steps.Select(ContextPlans.Explain));
                ShowPaletteResponse($"To get ready on {subject.Describe()} I'd: {plan}." +
                    (own is null ? "\n\nTo add your own apps, create protocol investigate: open …; put … on the left." : ""));
                SetPendingAutonomyAction($"get ready on {subject.Describe()}: {plan}", async () =>
                {
                    _pinnedSubject = subject;
                    try { await RunStepsAsync($"investigate {subject.Label}", steps); }
                    finally { _pinnedSubject = null; }
                }, why: "You asked me to get everything ready.", ifIgnored: "nothing is opened or searched.");
                return;
            }
            case ContextCommands.Defer:
            {
                var resolution = ResolveSubject(original);
                if (!resolution.Resolved) { await RespondAndSpeakAsync(resolution.Question!); return; }
                var subject = resolution.Subject!;
                var due = DueDateParser.Parse(detail, DateTime.Now) ?? NextWorkingDay(DateTime.Today).AddHours(17);
                var task = ContextPlans.Defer(subject, due, DateTimeOffset.Now);
                ShowPaletteResponse($"I'll add \"{task.Title}\", due {due:ddd d MMM}, with what we'd got to so far:\n\n{task.Description}");
                SetPendingAutonomyAction($"add \"{task.Title}\" as a task due {due:ddd d MMM}", async () =>
                {
                    var response = new GuardianActionResponse { ActionType = "context_defer", Message = "Deferred from the context thread.", Confidence = 95 };
                    response.Tasks.Add(new ProposedTask { Title = task.Title, Description = task.Description, DueAt = task.Due, Priority = "Normal", EstimatedMinutes = 45 });
                    var result = await _guardianApplyService.ApplyAsync(response);
                    if (result.CreatedTaskIds.Count == 0) { await RespondAndSpeakAsync("I couldn't add that task: " + string.Join(" ", result.Messages)); return; }
                    Workspace = await _workspaceCoordinator.RefreshAsync();
                    RecordDone($"Deferred: {task.Title} (due {due:ddd d MMM}).");
                    await RespondAndSpeakAsync($"Done. {task.Title} is on your list for {due:dddd}, with the notes.");
                }, why: "You said you'd do it later; this keeps what we'd found.", ifIgnored: "nothing is saved, and the context goes after 20 minutes.");
                return;
            }
        }
    }

    private void WhatAmIWorkingOn()
    {
        var now = DateTimeOffset.Now;
        var block = CalendarEvents.Where(e => !e.IsAllDay && !e.IsCancelled && e.Start <= now && e.End > now).OrderBy(e => e.End).FirstOrDefault();
        var (app, title) = ScreenContextService.Describe(_lastExternalWindow);
        var window = title.Length == 0 ? null : $"{(app.Length > 0 ? app + ": " : "")}{(title.Length > 70 ? title[..69] + "…" : title)}";
        var text = WorkingOn.Describe(new WorkingOn.Inputs(
            MissionActive ? Workspace.CurrentMission?.Title : null, MissionActive ? GetCurrentMissionElapsed() : TimeSpan.Zero,
            block is null ? null : CleanCalendarObjectiveTitle(block.Subject), block?.End.LocalDateTime,
            window, _contextThread.Recent(now), now));
        ShowPaletteResponse(text);
    }

    /// <summary>The subject "this" means; with nothing in the thread, the window you're in (title only, read here).</summary>
    private async Task<Subject?> SubjectOrCurrentWindowAsync(string text)
    {
        var resolution = ResolveSubject(text);
        if (resolution.Resolved) return resolution.Subject;
        if (_contextThread.Current(DateTimeOffset.Now) is null && _lastExternalWindow != IntPtr.Zero)
        {
            var (app, title) = ScreenContextService.Describe(_lastExternalWindow);
            // Words from the window's own text are picked here, on the PC; only those few words go any further.
            var body = await Task.Run(() => ScreenContextService.ReadText(_lastExternalWindow, 1500));
            if (title.Length > 0)
            {
                // Kept: the title and a few scrubbed search words. Not kept: the window's text itself.
                var subject = Subject.Create(SubjectKind.Screen, $"screen:{title}", title, "", DateTimeOffset.Now, app, windowTitle: title)
                    with { Keywords = ContextThread.Keywords(title).Concat(ContextThread.Keywords(body, byFrequency: true)).Distinct().Take(10).ToList() };
                PushSubject(subject);
                return subject;
            }
        }
        await RespondAndSpeakAsync(resolution.Question ?? "I'm not sure what you mean.");
        return null;
    }

    private static string SubjectWords(Subject s) => s.Kind == SubjectKind.Ticket && s.Label.Length > 0
        ? $"\"{s.Label}\""
        : string.Join(" ", s.Keywords.Take(6));

    private static string SeenBeforeQuestion(Subject s) => s.Kind switch
    {
        SubjectKind.Ticket => $"have we had anything like {SubjectWords(s)} before (other than #{s.TicketId})",
        SubjectKind.HistoryQuery => s.Label,
        _ => $"have we had anything like {SubjectWords(s)} before"
    };

    private static DateTime NextWorkingDay(DateTime d)
    {
        var next = d.AddDays(1);
        while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) next = next.AddDays(1);
        return next;
    }
}
