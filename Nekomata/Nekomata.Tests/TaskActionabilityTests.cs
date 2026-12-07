using Nekomata.Core.Missions.Candidates;
using Nekomata.Core.Workspace;
using Nekomata.Data.Repositories;
using Nekomata.Models.Guardian;
using Nekomata.Models.Projects;
using Nekomata.Models.Tasks;
using Nekomata.Models.Workspace;
using Xunit;

namespace Nekomata.Tests;

/// <summary>FU24 / L20 / L21: stored actionability, dependency loops, state changes, follow-ups and the planning gate.</summary>
public sealed class TaskActionabilityTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 10, 0, 0);

    private static NekomataTask T(long id, string title, string status = "Open", string state = "Ready", string? waitingOn = null,
        string? blocker = null, DateTime? followUp = null, DateTime? from = null, params TaskDependencyRef[] deps) =>
        new() { Id = id, Title = title, Status = status, WorkState = state, WaitingOn = waitingOn, BlockingReason = blocker,
                FollowUpAt = followUp, ActionableFrom = from, Dependencies = deps.ToList(), Priority = "Normal", EstimatedMinutes = 30 };

    private static TaskDependencyRef Dep(long task, long on, string title, string status) =>
        new() { TaskId = task, DependsOnTaskId = on, Title = title, Status = status };

    // ---------- the gate ----------

    [Theory]
    [InlineData("Ready", true)]
    [InlineData("In Progress", true)]
    [InlineData("Waiting on Colleague", false)]
    [InlineData("Waiting on Supplier", false)]
    [InlineData("Awaiting Decision", false)]
    [InlineData("Blocked", false)]
    [InlineData("Future", false)]       // no start date: premature
    [InlineData("Open", true)]          // the old status value reads as Ready
    public void Only_ready_and_in_progress_work_is_actionable(string state, bool actionable) =>
        Assert.Equal(actionable, TaskActionability.Assess(T(1, "x", state: state), Now).Actionable);

    [Fact]
    public void On_hold_and_completed_come_from_the_status_and_are_never_actionable()
    {
        Assert.Equal(WorkStates.OnHold, TaskActionability.StateOf(T(1, "x", status: "On Hold", state: "In Progress")));
        Assert.False(TaskActionability.Assess(T(1, "x", status: "On Hold"), Now).Actionable);
        Assert.False(TaskActionability.Assess(T(1, "x", status: "Completed"), Now).Actionable);
    }

    [Fact]
    public void Future_work_opens_only_on_its_earliest_start_date()
    {
        Assert.False(TaskActionability.Assess(T(1, "x", state: "Future", from: Now.AddDays(3)), Now).Actionable);
        Assert.Contains("until", TaskActionability.Assess(T(1, "x", from: Now.AddDays(3)), Now).Reason);
        Assert.True(TaskActionability.Assess(T(1, "x", state: "Future", from: Now.Date), Now).Actionable);
    }

    [Fact]
    public void Waiting_and_blocked_work_never_becomes_actionable_because_time_passed()
    {
        var waiting = T(1, "Licence renewal", state: "Waiting on Supplier", waitingOn: "Softcat", followUp: Now.AddDays(-30));
        var blocked = T(2, "Cutover", state: "Blocked", blocker: "No change approval", followUp: Now.AddDays(-30));
        foreach (var later in new[] { Now, Now.AddDays(60), Now.AddYears(1) })
        {
            Assert.False(TaskActionability.Assess(waiting, later).Actionable);
            Assert.False(TaskActionability.Assess(blocked, later).Actionable);
        }
        var gate = TaskActionability.Assess(waiting, Now);
        Assert.True(gate.FollowUpDue);
        Assert.Contains("Softcat", gate.Reason);
        Assert.Contains("Blocked: No change approval", TaskActionability.Assess(blocked, Now).Reason);
    }

    [Fact]
    public void Open_prerequisites_hold_a_task_and_their_completion_restores_it()
    {
        var task = T(5, "Decommission old server", deps: Dep(5, 4, "Migrate file shares", "Open"));
        var held = TaskActionability.Assess(task, Now);
        Assert.False(held.Actionable);
        Assert.Contains("#4 Migrate file shares", held.Reason);
        task.Dependencies[0].Status = "Completed";                        // the prerequisite was completed
        Assert.True(TaskActionability.Assess(task, Now).Actionable);
        task.Dependencies[0].Status = "On Hold";                          // held is not done
        Assert.False(TaskActionability.Assess(task, Now).Actionable);
    }

    // ---------- planning ----------

    [Fact]
    public void Planning_excludes_non_actionable_work_with_reasons_and_plans_due_follow_ups_as_separate_steps()
    {
        var workspace = new NekomataWorkspace
        {
            Tasks =
            [
                T(1, "Ready work"),
                T(2, "Underway", state: "In Progress"),
                T(3, "Licence renewal", state: "Waiting on Supplier", waitingOn: "Softcat", followUp: Now.AddDays(-1)),
                T(4, "Cutover", state: "Blocked", blocker: "No change approval"),
                T(5, "Budget sign-off", state: "Awaiting Decision", waitingOn: "FD", followUp: Now.AddDays(2)),
                T(6, "Next year's refresh", state: "Future", from: Now.AddMonths(2)),
                T(7, "Parked", status: "On Hold"),
                T(8, "Decommission", deps: Dep(8, 1, "Ready work", "Open")),
            ]
        };
        var candidates = new TaskMissionCandidateProvider { Now = () => Now }.GetCandidates(workspace).ToList();

        Assert.Equal(new long?[] { 1, 2 }, candidates.Where(c => c.SourceType == "Task").Select(c => c.TaskId));
        var followUp = Assert.Single(candidates, c => c.SourceType == "FollowUp");
        Assert.Null(followUp.TaskId);                                    // never schedules the waiting task itself
        Assert.Equal("Follow up with Softcat: Licence renewal", followUp.Title);
        Assert.Contains("stays out of the plan", followUp.Description);

        Assert.Equal(new long[] { 3, 4, 5, 6, 7, 8 }, workspace.PlanningExclusions.Select(e => e.TaskId));
        Assert.All(workspace.PlanningExclusions, e => Assert.False(string.IsNullOrWhiteSpace(e.Reason)));
        Assert.True(workspace.PlanningExclusions.Single(e => e.TaskId == 3).FollowUpScheduled);
        Assert.False(workspace.PlanningExclusions.Single(e => e.TaskId == 5).FollowUpScheduled); // not due yet
    }

    // ---------- dependency loops ----------

    [Fact]
    public void Dependency_loops_are_found_directly_indirectly_and_on_self()
    {
        (long, long)[] edges = [(2, 1), (3, 2)];                         // 2 needs 1, 3 needs 2
        Assert.Null(TaskDependencyGraph.FindCycle(edges, 4, [3]));
        Assert.Equal(new long[] { 1, 3, 2, 1 }, TaskDependencyGraph.FindCycle(edges, 1, [3]));
        Assert.NotNull(TaskDependencyGraph.FindCycle(edges, 1, [2]));
        Assert.NotNull(TaskDependencyGraph.FindCycle(edges, 5, [5]));
        Assert.Null(TaskDependencyGraph.FindCycle(edges, 3, [1]));       // replacing 3's own links is not a loop
    }

    // ---------- persistence through the service ----------

    private sealed class Store : ITaskRepository
    {
        public Dictionary<long, NekomataTask> Rows { get; } = [];
        public List<(long TaskId, long DependsOnTaskId)> Edges { get; } = [];
        public int Saves { get; private set; }
        public Task<List<NekomataTask>> GetOpenTasksAsync() => Task.FromResult(Rows.Values.Where(t => t.Status == "Open").Select(Copy).ToList());
        public Task<List<NekomataTask>> GetAllAsync() => Task.FromResult(Rows.Values.Select(Copy).ToList());
        public Task<NekomataTask?> GetByIdAsync(long id) => Task.FromResult(Rows.TryGetValue(id, out var t) ? Copy(t) : null);
        public Task<long> SaveAsync(NekomataTask task) { Saves++; Rows[task.Id] = Copy(task); return Task.FromResult(task.Id); }
        public Task DeleteAsync(long id) => Task.CompletedTask;
        public Task CompleteAsync(long id) { Rows[id].Status = "Completed"; Rows[id].CompletedAt = Now; return Task.CompletedTask; }
        public Task ReopenAsync(long id) { Rows[id].Status = "Open"; Rows[id].CompletedAt = null; return Task.CompletedTask; }
        public Task<int> CompleteOpenTasksForProjectAsync(long projectId) => Task.FromResult(0);
        public Task<IReadOnlyList<(long TaskId, long DependsOnTaskId)>> GetDependencyEdgesAsync() =>
            Task.FromResult<IReadOnlyList<(long TaskId, long DependsOnTaskId)>>(Edges.ToList());
        public Task SetDependenciesAsync(long taskId, IReadOnlyCollection<long> dependsOn)
        {
            Edges.RemoveAll(e => e.TaskId == taskId);
            Edges.AddRange(dependsOn.Select(d => (taskId, d)));
            return Task.CompletedTask;
        }
        private NekomataTask Copy(NekomataTask t) => new()
        {
            Id = t.Id, Title = t.Title, Status = t.Status, WorkState = t.WorkState, BlockingReason = t.BlockingReason, WaitingOn = t.WaitingOn,
            FollowUpAt = t.FollowUpAt, ActionableFrom = t.ActionableFrom, Priority = t.Priority, Owner = t.Owner, DueAt = t.DueAt,
            CompletedAt = t.CompletedAt,
            Dependencies = Edges.Where(e => e.TaskId == t.Id)
                .Select(e => Dep(t.Id, e.DependsOnTaskId, Rows[e.DependsOnTaskId].Title, Rows[e.DependsOnTaskId].Status)).ToList()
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

    private static (WorkItemService Service, Store Store, Memory Memory) Service(params NekomataTask[] tasks)
    {
        var store = new Store();
        foreach (var t in tasks) store.Rows[t.Id] = t;
        var memory = new Memory();
        return (new WorkItemService(store, new NoProjects(), new NoLoops(), memory), store, memory);
    }

    private static WorkTaskEdit Edit(string state, string? blocker = null, string? waiting = null, DateTime? followUp = null,
        DateTime? from = null, params long[] deps) =>
        new(state, "Normal", null, "David", new WorkActionabilityEdit(blocker, waiting, followUp, from, deps));

    [Fact]
    public async Task Actionability_fields_and_prerequisites_persist_and_are_recorded()
    {
        var (service, store, memory) = Service(T(1, "Migrate shares"), T(2, "Decommission"));
        var saved = await service.UpdateAsync(2, Edit("Waiting on Supplier", "Awaiting quote", "Softcat", Now.AddDays(3), null, 1));

        Assert.NotNull(saved);
        var row = store.Rows[2];
        Assert.Equal(("Open", "Waiting on Supplier", "Awaiting quote", "Softcat", (DateTime?)Now.AddDays(3)),
            (row.Status, row.WorkState, row.BlockingReason, row.WaitingOn, row.FollowUpAt));
        Assert.Equal(new[] { (2L, 1L) }, store.Edges);
        Assert.Equal(1, Assert.Single(saved!.Dependencies).DependsOnTaskId);
        var change = Assert.Single(memory.Added);
        Assert.Contains("waiting on: Softcat", change.Detail);
        Assert.Contains("depends on #1", change.Detail);
    }

    [Fact]
    public async Task On_hold_is_stored_in_the_status_and_resuming_returns_to_ready()
    {
        var (service, store, _) = Service(T(1, "Printer refresh", state: "Blocked", blocker: "Budget"));
        await service.UpdateAsync(1, Edit("On Hold", "Budget"));
        Assert.Equal("On Hold", store.Rows[1].Status);
        await service.UpdateAsync(1, Edit("Ready"));                    // resolve and resume: blocker cleared
        Assert.Equal(("Open", "Ready", (string?)null), (store.Rows[1].Status, store.Rows[1].WorkState, store.Rows[1].BlockingReason));
    }

    [Theory]
    [InlineData("Blocked", "Say what it's blocked by.")]
    [InlineData("Waiting on Colleague", "Say who it's waiting on.")]
    [InlineData("Future", "Set the earliest start date for future work.")]
    public async Task A_state_missing_what_it_needs_is_refused_and_nothing_is_saved(string state, string message)
    {
        var (service, store, memory) = Service(T(1, "Cutover"));
        var refused = await Assert.ThrowsAsync<WorkEditRejectedException>(() => service.UpdateAsync(1, Edit(state)));
        Assert.Equal(message, refused.Message);
        Assert.Equal(0, store.Saves);
        Assert.Empty(memory.Added);
    }

    [Fact]
    public async Task A_dependency_loop_is_refused_and_nothing_is_saved()
    {
        var (service, store, memory) = Service(T(1, "A"), T(2, "B"), T(3, "C"));
        store.Edges.AddRange([(2L, 1L), (3L, 2L)]);
        var loop = await Assert.ThrowsAsync<WorkEditRejectedException>(() => service.UpdateAsync(1, Edit("Ready", deps: 3)));
        Assert.Contains("#1 → #3 → #2 → #1", loop.Message);
        await Assert.ThrowsAsync<WorkEditRejectedException>(() => service.UpdateAsync(1, Edit("Ready", deps: 1)));
        await Assert.ThrowsAsync<WorkEditRejectedException>(() => service.UpdateAsync(1, Edit("Ready", deps: 99)));
        Assert.Equal(2, store.Edges.Count);
        Assert.Equal(0, store.Saves);
        Assert.Empty(memory.Added);
    }

    [Fact]
    public async Task Completing_a_prerequisite_restores_the_dependent_task_to_planning()
    {
        var (service, store, _) = Service(T(1, "Migrate shares"), T(2, "Decommission"));
        await service.UpdateAsync(2, Edit("Ready", deps: 1));
        var provider = new TaskMissionCandidateProvider { Now = () => Now };
        async Task<NekomataWorkspace> Workspace() => new() { Tasks = await store.GetOpenTasksAsync() };

        Assert.DoesNotContain(provider.GetCandidates(await Workspace()), c => c.TaskId == 2);
        Assert.True(await service.CompleteAsync(1));
        Assert.Contains(provider.GetCandidates(await Workspace()), c => c.TaskId == 2);
    }

    [Fact]
    public async Task The_old_four_part_edit_keeps_the_current_open_state()
    {
        var (service, store, _) = Service(T(1, "Licence renewal", state: "Waiting on Supplier", waitingOn: "Softcat"));
        await service.UpdateAsync(1, new WorkTaskEdit("Open", "High", null, "David"));
        Assert.Equal(("Waiting on Supplier", "Softcat", "High"), (store.Rows[1].WorkState, store.Rows[1].WaitingOn, store.Rows[1].Priority));
    }

    // ---------- the schema change ----------

    // ---------- other planning paths ----------

    [Fact]
    public void Tomorrows_carry_over_plans_only_work_that_will_be_actionable()
    {
        var today = new DateTime(2026, 12, 3);
        var plan = Nekomata.Core.Guardian.Outcomes.WrapUpPlanning.Build(
        [
            new NekomataTask { Id = 1, Title = "Due and ready", Status = "Open", DueAt = today },
            new NekomataTask { Id = 2, Title = "Due but waiting", Status = "Open", DueAt = today, WorkState = WorkStates.WaitingOnColleague, WaitingOn = "Sam" },
            new NekomataTask { Id = 3, Title = "Due but blocked", Status = "Open", DueAt = today, WorkState = WorkStates.Blocked, BlockingReason = "Access" },
            new NekomataTask { Id = 4, Title = "Starts tomorrow", Status = "Open", DueAt = today, ActionableFrom = today.AddDays(1) },
        ], today);
        Assert.Equal(new long?[] { 1, 4 }, plan.Select(x => x.TaskId).Order());
    }

    [Fact]
    public void A_schedule_request_for_a_task_that_is_not_actionable_is_explained_not_scheduled()
    {
        var blocked = new NekomataTask { Id = 7, Title = "Cutover", Status = "Open", WorkState = WorkStates.Blocked, BlockingReason = "No change approval" };
        var entity = new Nekomata.Core.Guardian.Commands.GuardianEntity(Nekomata.Core.Guardian.Commands.GuardianEntityType.Task, "7", "Cutover", blocked);
        var request = Nekomata.Core.Guardian.Commands.ScheduleRequestParser.Parse("schedule the cutover for Friday")!;
        var resolution = Nekomata.Core.Guardian.Commands.GuardianEntityResolver.Resolve(request.Target, [entity], request.Kind);
        var decision = Nekomata.Core.Guardian.Commands.ScheduleRequestParser.Decide(request, new DateTime(2026, 12, 2), resolution);
        Assert.False(decision.CanSchedule);
        Assert.Contains("Blocked: No change approval", decision.Question);
    }

    [Fact]
    public void Follow_up_keys_name_their_task()
    {
        Assert.Equal(42, TaskFollowUps.TaskIdOf(TaskFollowUps.Key(42)));
        Assert.Null(TaskFollowUps.TaskIdOf("knowbe4:1"));
        Assert.Null(TaskFollowUps.TaskIdOf(null));
    }
}
