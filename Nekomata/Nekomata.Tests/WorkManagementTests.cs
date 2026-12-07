using Nekomata.Core.Workspace;
using Nekomata.Data.Repositories;
using Nekomata.Models.Guardian;
using Nekomata.Models.Projects;
using Nekomata.Models.Tasks;
using Xunit;

namespace Nekomata.Tests;

/// <summary>The projects and tasks window: visibility, filtering, editing, persistence through the authoritative task
/// store (the same rows Autopilot, the Worker and the web read), completion, reopening, bulk completion and dependencies.</summary>
public sealed class WorkManagementTests
{
    private static NekomataTask Task(long id, string title, string status = "Open", long? project = null, string owner = "David",
        DateTime? due = null, string priority = "Normal") =>
        new() { Id = id, Title = title, Status = status, ProjectId = project, Owner = owner, DueAt = due, Priority = priority,
                CompletedAt = status == "Completed" ? new DateTime(2026, 12, 1) : null };

    private static readonly NekomataProject Migration = new() { Id = 1, Name = "Mail migration", Status = "Active", NextAction = "Book the cutover" };
    private static readonly NekomataProject Empty = new() { Id = 2, Name = "Printer refresh", Status = "On Hold" };

    private sealed class Store : ITaskRepository
    {
        public Dictionary<long, NekomataTask> Rows { get; } = [];
        public List<string> Calls { get; } = [];
        public Task<List<NekomataTask>> GetOpenTasksAsync() =>
            System.Threading.Tasks.Task.FromResult(Rows.Values.Where(t => t.Status.Equals("Open", StringComparison.OrdinalIgnoreCase)).Select(Copy).ToList());
        public Task<List<NekomataTask>> GetAllAsync() => System.Threading.Tasks.Task.FromResult(Rows.Values.Select(Copy).ToList());
        public Task<NekomataTask?> GetByIdAsync(long id) => System.Threading.Tasks.Task.FromResult(Rows.TryGetValue(id, out var t) ? Copy(t) : null);
        public Task<long> SaveAsync(NekomataTask task) { Calls.Add($"save {task.Id}"); Rows[task.Id] = Copy(task); return System.Threading.Tasks.Task.FromResult(task.Id); }
        public Task DeleteAsync(long id) { Rows.Remove(id); return System.Threading.Tasks.Task.CompletedTask; }
        public Task CompleteAsync(long taskId)
        {
            Calls.Add($"complete {taskId}");
            if (Rows.TryGetValue(taskId, out var t) && t.Status != "Completed") { t.Status = "Completed"; t.CompletedAt = DateTime.Now; }
            return System.Threading.Tasks.Task.CompletedTask;
        }
        public Task ReopenAsync(long taskId)
        {
            Calls.Add($"reopen {taskId}");
            if (Rows.TryGetValue(taskId, out var t)) { t.Status = "Open"; t.CompletedAt = null; }
            return System.Threading.Tasks.Task.CompletedTask;
        }
        public Task<int> CompleteOpenTasksForProjectAsync(long projectId) => System.Threading.Tasks.Task.FromResult(0);
        private static NekomataTask Copy(NekomataTask t) => new()
        {
            Id = t.Id, Title = t.Title, Description = t.Description, Status = t.Status, ProjectId = t.ProjectId, Owner = t.Owner,
            DueAt = t.DueAt, Priority = t.Priority, CompletedAt = t.CompletedAt, Source = t.Source, EstimatedMinutes = t.EstimatedMinutes
        };
    }

    private sealed class Projects(params NekomataProject[] items) : IProjectRepository
    {
        public Task<List<NekomataProject>> GetAllAsync() => System.Threading.Tasks.Task.FromResult(items.ToList());
        public Task<NekomataProject?> GetByIdAsync(long id) => System.Threading.Tasks.Task.FromResult(items.FirstOrDefault(p => p.Id == id));
        public Task<long> SaveAsync(NekomataProject project) => System.Threading.Tasks.Task.FromResult(project.Id);
        public Task DeleteAsync(long id) => System.Threading.Tasks.Task.CompletedTask;
    }

    private sealed class Loops(params GuardianOpenLoop[] items) : IGuardianOpenLoopRepository
    {
        public Task<GuardianOpenLoop> UpsertAsync(GuardianOpenLoop openLoop) => throw new InvalidOperationException("The window must not write open loops.");
        public Task<List<GuardianOpenLoop>> GetOpenAsync(int count = 200) => System.Threading.Tasks.Task.FromResult(items.ToList());
        public Task<List<GuardianOpenLoop>> GetAwaitingAsync(int count = 200) => System.Threading.Tasks.Task.FromResult(new List<GuardianOpenLoop>());
        public Task<bool> ResolveAsync(Guid id, GuardianLoopEvidence evidence) => System.Threading.Tasks.Task.FromResult(false);
    }

    private sealed class Memory : IGuardianMemoryRepository
    {
        public List<GuardianMemory> Added { get; } = [];
        public Task<long> AddAsync(GuardianMemory memory) { Added.Add(memory); return System.Threading.Tasks.Task.FromResult((long)Added.Count); }
        public Task<List<GuardianMemory>> GetRecentAsync(int count = 25) => System.Threading.Tasks.Task.FromResult(Added.ToList());
        public Task<List<GuardianMemory>> GetProjectMemoriesAsync(long projectId, int count = 25) => System.Threading.Tasks.Task.FromResult(new List<GuardianMemory>());
        public Task<List<GuardianMemory>> SearchAsync(string text, int count = 25) => System.Threading.Tasks.Task.FromResult(new List<GuardianMemory>());
    }

    private static (WorkItemService Service, Store Store, Memory Memory, List<long> Ingested) Service(params NekomataTask[] tasks)
    {
        var store = new Store();
        foreach (var t in tasks) store.Rows[t.Id] = t;
        var memory = new Memory();
        var ingested = new List<long>();
        var loops = new Loops(new GuardianOpenLoop { Type = OpenLoopType.AwaitingThem, Title = "Licence quote", WaitingOn = "Supplier", TaskId = 10,
            DueAt = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero) });
        return (new WorkItemService(store, new Projects(Migration, Empty), loops, memory,
            (id, _) => { ingested.Add(id); return System.Threading.Tasks.Task.CompletedTask; }), store, memory, ingested);
    }

    private static readonly NekomataTask[] Sample =
    [
        Task(10, "Cut over mailboxes", project: 1, due: new DateTime(2026, 12, 9)),
        Task(11, "Update DNS", "On Hold", project: 1),
        Task(12, "Retire old server", "Completed", project: 1),
        Task(13, "Renew SSL certificate", owner: "Sam"),
        Task(14, "Orphaned task", project: 99),
    ];

    [Fact]
    public async Task Every_project_and_task_is_visible_including_unscheduled_on_hold_and_projectless_ones()
    {
        var (service, _, _, _) = Service(Sample.Select(Clone).ToArray());
        var data = await service.LoadAsync();
        var board = WorkBoard.Build(data.Tasks, data.Projects, data.Loops, new WorkBoardFilter(WorkBoard.AllStatuses));

        Assert.Equal(new[] { "Mail migration", "Printer refresh", "No project" }, board.Select(p => p.Name).ToArray());
        Assert.Equal(new long[] { 10, 11, 12 }, board[0].Tasks.Select(t => t.Task.Id).ToArray()); // completed last
        Assert.Empty(board[1].Tasks);                                                                 // a project with no tasks still shows
        Assert.Equal(new long[] { 13, 14 }, board[2].Tasks.Select(t => t.Task.Id).OrderBy(i => i).ToArray()); // missing project → No project
        Assert.Equal((1, 1, 1), (board[0].OpenCount, board[0].OnHoldCount, board[0].CompletedCount));
        Assert.Equal(5, data.Tasks.Count);
    }

    [Fact]
    public void Filters_by_status_owner_project_and_text()
    {
        var tasks = Sample.Select(Clone).ToList();
        IReadOnlyList<NekomataProject> projects = [Migration, Empty];
        long[] Ids(WorkBoardFilter f) => WorkBoard.Build(tasks, projects, [], f, "David").SelectMany(p => p.Tasks).Select(t => t.Task.Id).OrderBy(i => i).ToArray();

        Assert.Equal(new long[] { 10, 11, 13, 14 }, Ids(new()));                                   // default: not completed
        Assert.Equal(new long[] { 12 }, Ids(new(WorkBoard.Completed)));
        Assert.Equal(new long[] { 11 }, Ids(new(WorkBoard.OnHold)));
        Assert.Equal(new long[] { 13 }, Ids(new(WorkBoard.AllStatuses, "Others")));
        Assert.Equal(new long[] { 13 }, Ids(new(WorkBoard.AllStatuses, "sam")));
        Assert.Equal(new long[] { 10, 11, 12, 14 }, Ids(new(WorkBoard.AllStatuses, WorkBoard.Me)));
        Assert.Equal(new long[] { 10, 11, 12 }, Ids(new(WorkBoard.AllStatuses, ProjectId: 1)));
        Assert.Equal(new long[] { 13, 14 }, Ids(new(WorkBoard.AllStatuses, ProjectId: 0)));
        Assert.Equal(new long[] { 13 }, Ids(new(WorkBoard.AllStatuses, Search: "ssl")));
        Assert.Single(WorkBoard.Build(tasks, projects, [], new(ProjectId: 1)));                    // only that project listed
        Assert.Equal(new[] { "Anyone", "Me", "Others", "Sam" }, WorkBoard.Owners(tasks, "David").ToArray());
    }

    [Fact]
    public async Task Edits_persist_to_the_task_store_and_are_recorded()
    {
        var (service, store, memory, _) = Service(Sample.Select(Clone).ToArray());
        var saved = await service.UpdateAsync(10, new WorkTaskEdit("On Hold", "high", new DateTime(2026, 12, 20), "Sam"));

        Assert.NotNull(saved);
        var row = store.Rows[10];
        Assert.Equal(("On Hold", "High", (DateTime?)new DateTime(2026, 12, 20), "Sam"), (row.Status, row.Priority, row.DueAt, row.Owner));
        Assert.Equal("TaskUpdated", Assert.Single(memory.Added).Category);
        Assert.Equal("User", memory.Added[0].Source);

        memory.Added.Clear();
        await service.UpdateAsync(10, new WorkTaskEdit("On Hold", "High", new DateTime(2026, 12, 20), "Sam")); // no change
        Assert.Empty(memory.Added);
        Assert.Null(await service.UpdateAsync(404, new WorkTaskEdit("Open", "Normal", null, "David")));
    }

    [Fact]
    public async Task Completing_and_reopening_use_the_store_and_keep_existing_side_effects()
    {
        var (service, store, memory, ingested) = Service(Sample.Select(Clone).ToArray());

        Assert.True(await service.CompleteAsync(10));
        Assert.Equal("Completed", store.Rows[10].Status);
        Assert.NotNull(store.Rows[10].CompletedAt);
        Assert.Equal(new long[] { 10 }, ingested.ToArray());                  // open-loop completion ingestion still runs
        Assert.Contains(memory.Added, m => m.Category == "TaskCompleted" && m.TaskId == 10);
        Assert.False(await service.CompleteAsync(10));                       // already done: nothing repeated
        Assert.Single(ingested);

        Assert.True(await service.ReopenAsync(10));
        Assert.Equal("Open", store.Rows[10].Status);
        Assert.Null(store.Rows[10].CompletedAt);
        Assert.Contains("reopen 10", store.Calls);

        // Choosing Completed in the status dropdown completes through the same path; choosing Open reopens.
        await service.UpdateAsync(13, new WorkTaskEdit("Completed", "Normal", null, "Sam"));
        Assert.Contains("complete 13", store.Calls);
        await service.UpdateAsync(13, new WorkTaskEdit("Open", "Normal", null, "Sam"));
        Assert.Contains("reopen 13", store.Calls);
        Assert.Equal("Open", store.Rows[13].Status);
    }

    [Fact]
    public async Task Bulk_completion_completes_only_open_tasks_once()
    {
        var (service, store, _, ingested) = Service(Sample.Select(Clone).ToArray());
        var done = await service.CompleteManyAsync([10, 11, 12, 13, 13, 404]);
        Assert.Equal(3, done);                                                // 12 was already completed; 404 doesn't exist
        Assert.All(new long[] { 10, 11, 13 }, id => Assert.Equal("Completed", store.Rows[id].Status));
        Assert.Equal(new long[] { 10, 11, 13 }, ingested.ToArray());
    }

    [Fact]
    public async Task Dependencies_and_follow_up_dates_are_shown_from_open_loops_and_never_written()
    {
        var (service, _, _, _) = Service(Sample.Select(Clone).ToArray());
        var data = await service.LoadAsync();
        var projectLoop = new GuardianOpenLoop { Type = OpenLoopType.ApprovalRequired, Title = "CAB approval", ProjectId = 1 };
        var board = WorkBoard.Build(data.Tasks, data.Projects, [.. data.Loops, projectLoop], new WorkBoardFilter(WorkBoard.AllStatuses));

        var cutover = board[0].Tasks.Single(t => t.Task.Id == 10);
        var dependency = Assert.Single(cutover.Dependencies);
        Assert.Equal("Waiting on", dependency.Kind);
        Assert.Contains("Supplier — Licence quote", dependency.Line);
        Assert.Contains("follow up Tue 8 Dec", dependency.Line);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero), cutover.NextFollowUp);
        Assert.True(Assert.Single(board[0].Dependencies).IsBlocker);          // project-level approval
    }

    private static NekomataTask Clone(NekomataTask t) => Task(t.Id, t.Title, t.Status, t.ProjectId, t.Owner, t.DueAt, t.Priority);
}
