using Nekomata.Data.Repositories;
using Nekomata.Models.Guardian;

namespace Nekomata.Core.Workspace;

/// <summary>
/// The follow-up step planned for a waiting or blocked task ("task-followup:{id}"). Completing it records the chase and
/// clears the task's follow-up date, so the same follow-up isn't planned again; the task itself is not completed and keeps
/// its state, blocker and waiting-on until the user changes them.
/// </summary>
public static class TaskFollowUps
{
    public const string KeyPrefix = "task-followup:";

    public static string Key(long taskId) => KeyPrefix + taskId;

    public static long? TaskIdOf(string? sourceRecordId) =>
        sourceRecordId is not null && sourceRecordId.StartsWith(KeyPrefix, StringComparison.Ordinal) &&
        long.TryParse(sourceRecordId[KeyPrefix.Length..], out var id) ? id : null;

    /// <summary>Records a completed follow-up. Returns false when it isn't a task follow-up or the task is gone.</summary>
    public static async Task<bool> RecordDoneAsync(ITaskRepository tasks, IGuardianMemoryRepository? memory, string? sourceRecordId, DateTime now)
    {
        if (TaskIdOf(sourceRecordId) is not { } id || await tasks.GetByIdAsync(id) is not { } task) return false;
        var due = task.FollowUpAt;
        task.FollowUpAt = null; // the chase is done; the user sets the next date if another is needed
        await tasks.SaveAsync(task);
        if (memory is not null)
            await memory.AddAsync(new GuardianMemory
            {
                Category = "TaskFollowedUp", Importance = 35, Source = "Guardian", TaskId = task.Id, ProjectId = task.ProjectId,
                Summary = $"Followed up on '{task.Title}'" + (string.IsNullOrWhiteSpace(task.WaitingOn) ? "." : $" with {task.WaitingOn}."),
                Detail = $"Follow-up due {due:yyyy-MM-dd}, done {now:yyyy-MM-dd HH:mm}. The task stays {TaskActionability.StateOf(task)}."
            });
        return true;
    }
}
