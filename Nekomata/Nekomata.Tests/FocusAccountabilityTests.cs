using Nekomata.Core.Guardian.Commands;
using Nekomata.Core.Guardian.Outcomes;
using Nekomata.Core.Planning;
using Nekomata.Core.Workspace;
using Nekomata.Data.Repositories;
using Nekomata.Models.Guardian;
using Nekomata.Models.Missions;
using Nekomata.Models.Planning;
using Nekomata.Models.Projects;
using Nekomata.Models.Tasks;
using Nekomata.Models.Workspace;
using Xunit;

namespace Nekomata.Tests;

/// <summary>Focus accountability: a Guardian block running with no focus session (Monday 7 December 2026, 10:00 to 11:30).</summary>
public sealed class FocusAccountabilityTests
{
    private static DateTimeOffset At(int hour, int minute = 0)
    {
        var local = new DateTime(2026, 12, 7, hour, minute, 0);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }
    private static readonly FocusBlock Block = new("evt-1", "Mail migration", At(10), At(11, 30), 1);
    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(10);

    private sealed class Journal : IWorkdayEventRepository
    {
        public List<WorkdayEvent> Events { get; } = [];
        public Task AddAsync(WorkdayEvent entry) { Events.Add(entry); return Task.CompletedTask; }
        public Task<List<WorkdayEvent>> GetBetweenAsync(DateTimeOffset from, DateTimeOffset to, int count = 500) => Task.FromResult(Events.ToList());
        public Task<List<WorkdayEvent>> SearchAsync(string query, int count = 100) => Task.FromResult(new List<WorkdayEvent>());
        public Task<bool> ExistsAsync(string eventType, string externalId) =>
            Task.FromResult(Events.Any(e => e.EventType == eventType && e.ExternalId == externalId));
    }

    private sealed class Tasks : ITaskRepository
    {
        public Dictionary<long, NekomataTask> Rows { get; } = [];
        public Task<List<NekomataTask>> GetOpenTasksAsync() => Task.FromResult(Rows.Values.Where(t => t.Status == "Open").Select(Copy).ToList());
        public Task<List<NekomataTask>> GetAllAsync() => Task.FromResult(Rows.Values.Select(Copy).ToList());
        public Task<NekomataTask?> GetByIdAsync(long id) => Task.FromResult(Rows.TryGetValue(id, out var t) ? Copy(t) : null);
        public Task<long> SaveAsync(NekomataTask task) { Rows[task.Id] = Copy(task); return Task.FromResult(task.Id); }
        public Task DeleteAsync(long id) => Task.CompletedTask;
        public Task CompleteAsync(long id) { Rows[id].Status = "Completed"; return Task.CompletedTask; }
        public Task ReopenAsync(long id) { Rows[id].Status = "Open"; return Task.CompletedTask; }
        public Task<int> CompleteOpenTasksForProjectAsync(long projectId) => Task.FromResult(0);
        private static NekomataTask Copy(NekomataTask t) => new()
        {
            Id = t.Id, Title = t.Title, Status = t.Status, WorkState = t.WorkState, BlockingReason = t.BlockingReason, WaitingOn = t.WaitingOn,
            FollowUpAt = t.FollowUpAt, ActionableFrom = t.ActionableFrom, Priority = t.Priority, Owner = t.Owner, DueAt = t.DueAt,
            EstimatedMinutes = t.EstimatedMinutes, ActualMinutes = t.ActualMinutes, ProjectId = t.ProjectId,
        };
    }

    private sealed class NoProjects : IProjectRepository
    {
        public Task<List<NekomataProject>> GetAllAsync() => Task.FromResult(new List<NekomataProject>());
        public Task<NekomataProject?> GetByIdAsync(long id) => Task.FromResult<NekomataProject?>(null);
        public Task<long> SaveAsync(NekomataProject project) => Task.FromResult(project.Id);
        public Task DeleteAsync(long id) => Task.CompletedTask;
    }

    private sealed class NoLoops : IGuardianOpenLoopRepository
    {
        public Task<GuardianOpenLoop> UpsertAsync(GuardianOpenLoop openLoop) => throw new InvalidOperationException();
        public Task<List<GuardianOpenLoop>> GetOpenAsync(int count = 200) => Task.FromResult(new List<GuardianOpenLoop>());
        public Task<List<GuardianOpenLoop>> GetAwaitingAsync(int count = 200) => Task.FromResult(new List<GuardianOpenLoop>());
        public Task<bool> ResolveAsync(Guid id, GuardianLoopEvidence evidence) => Task.FromResult(false);
    }

    private sealed class Memory : IGuardianMemoryRepository
    {
        public List<GuardianMemory> Added { get; } = [];
        public Task<long> AddAsync(GuardianMemory memory) { Added.Add(memory); return Task.FromResult((long)Added.Count); }
        public Task<List<GuardianMemory>> GetRecentAsync(int count = 25) => Task.FromResult(Added.ToList());
        public Task<List<GuardianMemory>> GetProjectMemoriesAsync(long projectId, int count = 25) => Task.FromResult(new List<GuardianMemory>());
        public Task<List<GuardianMemory>> SearchAsync(string text, int count = 25) => Task.FromResult(new List<GuardianMemory>());
    }

    private static (FocusAccountabilityService Service, Journal Journal, Tasks Tasks) Make(Journal? journal = null, Tasks? tasks = null)
    {
        journal ??= new Journal();
        tasks ??= new Tasks();
        tasks.Rows.TryAdd(1, new NekomataTask { Id = 1, Title = "Mail migration", Status = "Open", Owner = "David", EstimatedMinutes = 240, ActualMinutes = 60, Priority = "High" });
        var work = new WorkItemService(tasks, new NoProjects(), new NoLoops(), new Memory());
        return (new FocusAccountabilityService(new WorkdayJournalService(journal), work), journal, tasks);
    }

    private static readonly MissionCandidate[] Ranked =
    [
        new() { SourceType = "Task", TaskId = 1, Title = "Mail migration", Rank = 1, Score = 90, EstimatedMinutes = 180 },
        new() { SourceType = "Task", TaskId = 2, Title = "Licence true-up", Rank = 2, Score = 70, EstimatedMinutes = 45 },
        new() { SourceType = "Task", TaskId = 3, Title = "Asset audit", Rank = 3, Score = 60, EstimatedMinutes = 300 },
    ];

    [Theory]
    [InlineData(10, 5, false, false, false, false)]     // too early
    [InlineData(10, 10, false, false, false, true)]     // ten minutes in, not started
    [InlineData(10, 20, true, false, false, false)]     // already on it
    [InlineData(10, 20, false, true, false, false)]     // in a meeting
    [InlineData(10, 20, false, false, true, false)]     // away
    [InlineData(11, 25, false, false, false, false)]    // five minutes left: not worth it
    public void A_reminder_is_due_only_after_the_delay_and_outside_meetings(int hour, int minute, bool focusing, bool meeting, bool away, bool due) =>
        Assert.Equal(due, FocusAccountabilityService.ShouldRemind(Block, At(hour, minute), Delay, focusing, meeting, away));

    [Fact]
    public async Task A_missed_start_is_recorded_once_and_never_repeated_even_after_a_restart()
    {
        var journal = new Journal();
        var (service, _, tasks) = Make(journal);
        var task = (await tasks.GetByIdAsync(1))!;

        var first = await service.RemindIfDueAsync(Block, task, Ranked, At(10, 12), Delay, false, false, false);
        Assert.NotNull(first);
        Assert.True(first!.WorkIsActionable);
        Assert.Contains("start it", first.Message);
        Assert.Contains("blocked", first.Message);
        Assert.DoesNotContain("drift", first.Message, StringComparison.OrdinalIgnoreCase);       // no criticism
        var missed = Assert.Single(journal.Events);
        Assert.Equal((FocusAccountabilityService.MissedStart, "evt-1", (long?)1), (missed.EventType, missed.ExternalId, missed.TaskId));

        Assert.Null(await service.RemindIfDueAsync(Block, task, Ranked, At(10, 20), Delay, false, false, false));
        var (afterRestart, _, _) = Make(journal);                                                  // same journal, new process
        Assert.Null(await afterRestart.RemindIfDueAsync(Block, task, Ranked, At(10, 30), Delay, false, false, false));
        Assert.Single(journal.Events);

        var next = Block with { Id = "evt-2", Start = At(13), End = At(14) };
        Assert.NotNull(await service.RemindIfDueAsync(next, task, Ranked, At(13, 15), Delay, false, false, false));
    }

    [Theory]
    [InlineData(WorkStates.Blocked, null, "blocked: firewall change pending")]
    [InlineData(WorkStates.WaitingOnSupplier, "Softcat", "waiting on softcat")]
    public void When_the_blocks_work_cant_go_ahead_the_best_alternative_is_recommended(string state, string? waiting, string reason)
    {
        var task = new NekomataTask { Id = 1, Title = "Mail migration", Status = "Open", WorkState = state, WaitingOn = waiting,
            BlockingReason = state == WorkStates.Blocked ? "Firewall change pending" : null };
        var reminder = FocusAccountabilityService.Compose(Block, task, Ranked, At(10, 12));
        Assert.False(reminder.WorkIsActionable);
        Assert.Contains(reason, reminder.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Licence true-up", reminder.Alternative!.Title);                              // fits the 78 minutes left; never task 1
        Assert.Contains("say start Licence true-up", reminder.Message);
    }

    [Fact]
    public void With_little_time_left_and_nothing_that_fits_there_is_no_forced_alternative()
    {
        var task = new NekomataTask { Id = 1, Title = "Mail migration", Status = "On Hold" };
        var reminder = FocusAccountabilityService.Compose(Block with { End = At(10, 30) }, task, Ranked, At(10, 12));
        Assert.Null(reminder.Alternative);
        Assert.Contains("push it", reminder.Message);
    }

    [Fact]
    public async Task Interrupted_by_urgent_work_records_the_reason_and_keeps_the_work_as_it_was()
    {
        var (service, journal, tasks) = Make();
        var before = (await tasks.GetByIdAsync(1))!;
        var result = await service.RespondAsync(FocusResponseKind.Interrupted, Block, before, "a P1 outage", null, Ranked, At(10, 20));
        Assert.True(result.Applied);
        Assert.Contains("remaining effort (3h) is kept", result.Message);
        var task = (await tasks.GetByIdAsync(1))!;
        Assert.Equal(("Open", WorkStates.Ready, 60), (task.Status, task.WorkState, task.ActualMinutes));
        var e = Assert.Single(journal.Events);
        Assert.Equal((FocusAccountabilityService.Interrupted, "a P1 outage", "evt-1"), (e.EventType, e.Narrative, e.ExternalId));
    }

    [Fact]
    public async Task Blocked_needs_a_reason_then_blocks_the_task_and_offers_an_alternative()
    {
        var (service, journal, tasks) = Make();
        var task = (await tasks.GetByIdAsync(1))!;
        var ask = await service.RespondAsync(FocusResponseKind.Blocked, Block, task, "", null, Ranked, At(10, 20));
        Assert.False(ask.Applied);
        Assert.Equal("What's Mail migration blocked by?", ask.Message);
        Assert.Empty(journal.Events);

        var done = await service.RespondAsync(FocusResponseKind.Blocked, Block, task, "the firewall change", null, Ranked, At(10, 20));
        Assert.True(done.Applied);
        var stored = (await tasks.GetByIdAsync(1))!;
        Assert.Equal((WorkStates.Blocked, "the firewall change", "Open"), (stored.WorkState, stored.BlockingReason, stored.Status));
        Assert.False(TaskActionability.Assess(stored, At(10, 21).LocalDateTime).Actionable);
        Assert.Contains("say start Licence true-up", done.Message);
        Assert.Equal(FocusAccountabilityService.Blocked, Assert.Single(journal.Events).EventType);
    }

    [Fact]
    public async Task Deferring_needs_a_reason_and_holds_the_work_until_its_day_where_the_weekly_plan_picks_it_up()
    {
        var (service, journal, tasks) = Make();
        var task = (await tasks.GetByIdAsync(1))!;
        Assert.False((await service.RespondAsync(FocusResponseKind.Deferred, Block, task, null, new DateOnly(2026, 12, 10), Ranked, At(10, 20))).Applied);

        var result = await service.RespondAsync(FocusResponseKind.Deferred, Block, task, "the supplier is late", new DateOnly(2026, 12, 10), Ranked, At(10, 20));
        Assert.True(result.Applied);
        var stored = (await tasks.GetByIdAsync(1))!;
        Assert.Equal((new DateTime(2026, 12, 10), "Open", 60), (stored.ActionableFrom, stored.Status, stored.ActualMinutes));
        Assert.Equal("Until 2026-12-10", Assert.Single(journal.Events).Outcome);

        // Rescheduling: the weekly plan places the remaining effort from the deferred day, once.
        var workspace = new NekomataWorkspace { Tasks = await tasks.GetOpenTasksAsync() };
        var days = WeeklyPlanning.WorkingWeek(At(10, 20), new WorkingDaySettings());
        var (work, _) = WeeklyPlanning.WorkFrom(workspace, days, "David");
        var item = Assert.Single(work, w => w.TaskId == 1);
        Assert.Equal(new DateOnly(2026, 12, 10), item.EarliestDay);
        var plan = WeeklyAllocationPlanner.Plan(days, [], work, new WeeklyPlanOptions(), At(10, 20));
        Assert.All(plan.Blocks, b => Assert.True(b.Start.LocalDateTime.Date >= new DateTime(2026, 12, 10)));
        Assert.Equal(180, plan.Blocks.Sum(b => b.Minutes));                                       // the remaining 3h, not 4h
    }

    [Theory]
    [InlineData("it's blocked by the firewall change", "Blocked", "the firewall change")]
    [InlineData("blocked: waiting for the CAB", "Blocked", "waiting for the CAB")]
    [InlineData("I was interrupted by a P1", "Interrupted", "a P1")]
    [InlineData("interrupted by urgent work", "Interrupted", "")]
    [InlineData("urgent work came up: server down", "Interrupted", "server down")]
    [InlineData("defer it till Thursday because the supplier is late", "Deferred", "the supplier is late")]
    public void Answers_to_a_reminder_are_recognised(string input, string kind, string reason)
    {
        var match = GuardianCommandParser.Parse(input);
        Assert.Equal(GuardianCommandIntent.FocusResponse, match.Intent);
        Assert.Equal((kind, reason), (match.Argument, match.Detail));
        Assert.Equal("Thursday", FocusResponseParser.Parse("defer it till Thursday because the supplier is late")!.DayPhrase);
    }

    [Theory]
    [InlineData("start it", GuardianCommandIntent.StartCurrentBlock)]
    [InlineData("push it", GuardianCommandIntent.PushCurrentBlock)]
    public void Start_and_reschedule_keep_their_commands(string input, GuardianCommandIntent intent) =>
        Assert.Equal(intent, GuardianCommandParser.Parse(input).Intent);
}
