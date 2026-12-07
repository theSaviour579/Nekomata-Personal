using Nekomata.Models.Tasks;

namespace Nekomata.Data.Repositories;

public interface ITaskRepository
{
    Task<List<NekomataTask>> GetOpenTasksAsync();

    /// <summary>Every task whatever its status (open, on hold, completed), for the projects and tasks window. The default
    /// keeps older implementations working with open tasks only.</summary>
    Task<List<NekomataTask>> GetAllAsync() => GetOpenTasksAsync();

    Task<NekomataTask?> GetByIdAsync(long id);

    Task<long> SaveAsync(NekomataTask task);

    Task DeleteAsync(long id);

    Task CompleteAsync(long taskId);

    Task ReopenAsync(long taskId);

    Task<int> CompleteOpenTasksForProjectAsync(long projectId);

    /// <summary>Every prerequisite link (task → the task it depends on), for cycle checks.</summary>
    Task<IReadOnlyList<(long TaskId, long DependsOnTaskId)>> GetDependencyEdgesAsync() =>
        Task.FromResult<IReadOnlyList<(long TaskId, long DependsOnTaskId)>>([]);

    /// <summary>Replaces a task's prerequisites. Implementations that don't store dependencies refuse rather than
    /// silently dropping them.</summary>
    Task SetDependenciesAsync(long taskId, IReadOnlyCollection<long> dependsOn) =>
        throw new NotSupportedException("This task store doesn't record dependencies.");
}

/// <summary>A dependency change the task store refused (an unknown prerequisite, a task depending on itself, or deleting
/// a task that others still depend on).</summary>
public sealed class TaskDependencyException(string message) : InvalidOperationException(message);
