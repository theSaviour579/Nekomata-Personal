using Nekomata.Data.Repositories;
using Nekomata.Models.Guardian;
using Nekomata.Models.Projects;
using Nekomata.Models.Tasks;

namespace Nekomata.Core.Workspace;

public sealed record WorkBoardData(IReadOnlyList<NekomataTask> Tasks, IReadOnlyList<NekomataProject> Projects, IReadOnlyList<GuardianOpenLoop> Loops);

/// <summary>A change the user asked for in the projects and tasks window. Status is a work state (Ready … Completed); the
/// old "Open" keeps the task's current open state. <paramref name="Actionability"/> null leaves those fields as they are;
/// when given, its values are exact (null clears).</summary>
public sealed record WorkTaskEdit(string Status, string Priority, DateTime? DueAt, string Owner, WorkActionabilityEdit? Actionability = null);

/// <summary>Blocker, waiting-on, follow-up, earliest start and prerequisites, as edited. DependsOn null leaves them alone.</summary>
public sealed record WorkActionabilityEdit(string? BlockingReason, string? WaitingOn, DateTime? FollowUpAt, DateTime? ActionableFrom,
    IReadOnlyList<long>? DependsOn = null);

/// <summary>An edit that can't be applied as asked (a state missing what it needs, or a dependency loop). Nothing is saved.</summary>
public sealed class WorkEditRejectedException(string message) : InvalidOperationException(message);

/// <summary>
/// Reads and changes tasks through the authoritative stores only (<see cref="ITaskRepository"/>, the same rows the
/// Worker, the web app and Autopilot read), so nothing is kept anywhere else. Completion and reopening use the
/// repository's own Complete and Reopen (which set and clear completed_at) and keep the existing side effects:
/// a Guardian memory entry and the open-loop completion ingestion. Every change is recorded as a Guardian memory
/// (Source "User"), as task completion already was.
/// </summary>
public sealed class WorkItemService(
    ITaskRepository tasks,
    IProjectRepository projects,
    IGuardianOpenLoopRepository loops,
    IGuardianMemoryRepository memory,
    Func<long, string, Task>? onCompleted = null)
{
    public async Task<WorkBoardData> LoadAsync()
    {
        var taskList = await tasks.GetAllAsync();
        var projectList = await projects.GetAllAsync();
        IReadOnlyList<GuardianOpenLoop> loopList;
        try { loopList = await loops.GetOpenAsync(1000); }
        catch { loopList = []; } // dependencies are context only; the tasks still show without them
        return new(taskList, projectList, loopList);
    }

    /// <summary>Applies an edit to the current stored task (re-read first, so nothing else is overwritten with stale
    /// values). Returns the stored task afterwards, or null if it no longer exists. Throws <see cref="WorkEditRejectedException"/>
    /// (saving nothing) when a state lacks what it needs or a prerequisite would make a loop.</summary>
    public async Task<NekomataTask?> UpdateAsync(long taskId, WorkTaskEdit edit)
    {
        var task = await tasks.GetByIdAsync(taskId);
        if (task is null) return null;
        var current = TaskActionability.StateOf(task);
        var target = string.IsNullOrWhiteSpace(edit.Status) ? current
            : edit.Status.Trim().Equals(WorkBoard.Open, StringComparison.OrdinalIgnoreCase)
                ? (current is WorkStates.Completed or WorkStates.OnHold ? WorkStates.Ready : current)
                : WorkStates.Normalize(edit.Status);
        var act = edit.Actionability;
        var blocking = act is null ? task.BlockingReason : Clean(act.BlockingReason);
        var waiting = act is null ? task.WaitingOn : Clean(act.WaitingOn);
        var followUp = act is null ? task.FollowUpAt : act.FollowUpAt;
        var from = act is null ? task.ActionableFrom : act.ActionableFrom;
        if (target != WorkStates.Completed && TaskActionability.ValidateTransition(target, blocking, waiting, from) is { } problem)
            throw new WorkEditRejectedException(problem);

        var oldDeps = task.Dependencies.Select(d => d.DependsOnTaskId).ToHashSet();
        var newDeps = act?.DependsOn?.Distinct().ToList();
        var depsChanged = newDeps is not null && !oldDeps.SetEquals(newDeps);
        if (depsChanged)
        {
            if (newDeps!.Contains(taskId)) throw new WorkEditRejectedException("A task can't depend on itself.");
            foreach (var id in newDeps)
                if (await tasks.GetByIdAsync(id) is null) throw new WorkEditRejectedException($"There is no task #{id}.");
            if (TaskDependencyGraph.FindCycle(await tasks.GetDependencyEdgesAsync(), taskId, newDeps) is { } loop)
                throw new WorkEditRejectedException($"That would make a loop: {string.Join(" → ", loop.Select(id => $"#{id}"))}.");
        }

        var before = Describe(task);
        var wasCompleted = WorkBoard.IsCompleted(task);
        var completing = !wasCompleted && target == WorkStates.Completed;
        var reopening = wasCompleted && target != WorkStates.Completed;

        if (reopening)
        {
            await tasks.ReopenAsync(taskId);
            task = await tasks.GetByIdAsync(taskId) ?? task;
        }

        var priority = WorkBoard.Priorities.FirstOrDefault(p => p.Equals(edit.Priority ?? task.Priority, StringComparison.OrdinalIgnoreCase)) ?? task.Priority;
        var owner = string.IsNullOrWhiteSpace(edit.Owner) ? task.Owner : edit.Owner.Trim();
        // On Hold and Completed live in the status every other reader uses; the open states in work_state.
        var status = completing || wasCompleted && !reopening ? task.Status : target == WorkStates.OnHold ? WorkBoard.OnHold : WorkBoard.Open;
        var workState = target is WorkStates.OnHold or WorkStates.Completed ? WorkStates.Normalize(task.WorkState) : target;
        if (workState is WorkStates.OnHold or WorkStates.Completed) workState = WorkStates.Ready;
        // Prerequisites first: the store re-checks for loops under its lock, so a clash with a simultaneous edit is
        // refused before anything else about the task changes.
        if (depsChanged)
        {
            try { await tasks.SetDependenciesAsync(taskId, newDeps!); }
            catch (TaskDependencyException clash) { throw new WorkEditRejectedException(clash.Message); }
        }
        var changed = task.Priority != priority || task.Owner != owner || task.DueAt != edit.DueAt || task.Status != status ||
                      task.WorkState != workState || task.BlockingReason != blocking || task.WaitingOn != waiting ||
                      task.FollowUpAt != followUp || task.ActionableFrom != from;
        if (changed)
        {
            task.Priority = priority;
            task.Owner = owner;
            task.DueAt = edit.DueAt;
            task.Status = status;
            task.WorkState = workState;
            task.BlockingReason = blocking;
            task.WaitingOn = waiting;
            task.FollowUpAt = followUp;
            task.ActionableFrom = from;
            await tasks.SaveAsync(task);
        }
        if (depsChanged) task = await tasks.GetByIdAsync(taskId) ?? task;

        if (completing)
        {
            await CompleteCoreAsync(task);
            task = await tasks.GetByIdAsync(taskId) ?? task;
        }
        else if (changed || reopening || depsChanged)
        {
            await Remember(reopening ? "TaskReopened" : "TaskUpdated", task,
                reopening ? $"Reopened task '{task.Title}'." : $"Updated task '{task.Title}'.",
                $"Before: {before}\nAfter: {Describe(task)}");
        }
        return task;
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Describe(NekomataTask t)
    {
        var parts = new List<string> { $"{t.Status}/{t.Priority}/{t.DueAt:yyyy-MM-dd}/{t.Owner}", TaskActionability.StateOf(t) };
        if (t.BlockingReason is { Length: > 0 } b) parts.Add($"blocked by: {b}");
        if (t.WaitingOn is { Length: > 0 } w) parts.Add($"waiting on: {w}");
        if (t.FollowUpAt is { } f) parts.Add($"follow up {f:yyyy-MM-dd}");
        if (t.ActionableFrom is { } a) parts.Add($"from {a:yyyy-MM-dd}");
        if (t.Dependencies.Count > 0) parts.Add("depends on " + string.Join(", ", t.Dependencies.Select(d => $"#{d.DependsOnTaskId}")));
        return string.Join(" · ", parts);
    }

    public async Task<bool> CompleteAsync(long taskId)
    {
        var task = await tasks.GetByIdAsync(taskId);
        if (task is null || WorkBoard.IsCompleted(task)) return false;
        await CompleteCoreAsync(task);
        return true;
    }

    public async Task<bool> ReopenAsync(long taskId)
    {
        var task = await tasks.GetByIdAsync(taskId);
        if (task is null || !WorkBoard.IsCompleted(task)) return false;
        await tasks.ReopenAsync(taskId);
        await Remember("TaskReopened", task, $"Reopened task '{task.Title}'.", "");
        return true;
    }

    /// <summary>Bulk completion (the caller confirms first). Already-completed or missing tasks are skipped.</summary>
    public async Task<int> CompleteManyAsync(IEnumerable<long> taskIds)
    {
        var done = 0;
        foreach (var id in taskIds.Distinct())
            if (await CompleteAsync(id)) done++;
        return done;
    }

    private async Task CompleteCoreAsync(NekomataTask task)
    {
        await tasks.CompleteAsync(task.Id);
        await Remember("TaskCompleted", task, $"Completed task '{task.Title}'.",
            $"Priority: {task.Priority}\nEstimated time: {task.EstimatedMinutes} minutes\nBusiness value: {task.EstimatedBusinessValue:C}");
        if (onCompleted is not null) await onCompleted(task.Id, task.Title);
    }

    private Task Remember(string category, NekomataTask task, string summary, string detail) =>
        memory.AddAsync(new GuardianMemory
        {
            Category = category, Importance = category == "TaskCompleted" ? 55 : 40, Source = "User",
            Summary = summary, Detail = detail, ProjectId = task.ProjectId, TaskId = task.Id
        });
}
