using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nekomata.Core.Workspace;
using Nekomata.Models.Projects;
using Nekomata.Models.Tasks;

namespace Nekomata.UI.ViewModels;

/// <summary>A project choice in the filter ("All projects", "No project", or a project).</summary>
public sealed record WorkProjectChoice(long? Id, string Name);

/// <summary>One task row. Changing state, priority, due date, owner or the actionability fields saves straight away
/// (text fields when they lose focus).</summary>
public sealed partial class WorkTaskRow : ObservableObject
{
    private readonly Func<WorkTaskRow, Task> _save;
    private bool _ready;

    public WorkTaskRow(WorkBoardTask item, Func<WorkTaskRow, Task> save)
    {
        Item = item;
        _save = save;
        // The dropdowns show the canonical spelling; an unrecognised value is kept as it is.
        Status = TaskActionability.StateOf(item.Task);
        Priority = WorkBoard.Priorities.FirstOrDefault(p => p.Equals(item.Task.Priority, StringComparison.OrdinalIgnoreCase)) ?? item.Task.Priority;
        DueAt = item.Task.DueAt;
        Owner = item.Task.Owner ?? "";
        BlockingReason = item.Task.BlockingReason ?? "";
        WaitingOn = item.Task.WaitingOn ?? "";
        FollowUpAt = item.Task.FollowUpAt;
        ActionableFrom = item.Task.ActionableFrom;
        DependsOnText = string.Join(", ", item.Task.Dependencies.Select(d => d.DependsOnTaskId));
        _ready = true;
    }

    public TaskActionabilityResult Gate => Item.Gate;
    public bool IsActionable => Gate.Actionable;
    public bool IsNotActionable => !Gate.Actionable && !IsCompleted;
    /// <summary>"ACTIONABLE" or "NOT ACTIONABLE · why", from the same gate planning uses.</summary>
    public string GateText => IsCompleted ? "" : Gate.Actionable ? $"ACTIONABLE · {Gate.State}" : $"NOT ACTIONABLE · {Gate.Reason}";
    public string NextStepText => IsCompleted || Gate.Actionable || Gate.NextStep.Length == 0 ? "" : $"Next: {Gate.NextStep}" + (Gate.FollowUpDue ? " (follow-up due: planned as its own step)" : "");
    public string PrerequisiteText => Task.Dependencies.Count == 0 ? "" :
        "Depends on: " + string.Join("; ", Task.Dependencies.Select(d => $"#{d.DependsOnTaskId} {d.Title} ({(d.IsResolved ? "done" : d.Status.ToLowerInvariant())})"));
    public bool CanResume => IsNotActionable;

    /// <summary>Several fields set as one change (resolve and resume): saved once at the end.</summary>
    public void Batch(Action change)
    {
        _ready = false;
        try { change(); } finally { _ready = true; }
        Save();
    }

    public WorkBoardTask Item { get; }
    public NekomataTask Task => Item.Task;
    public long Id => Task.Id;
    public string Title => Task.Title;
    public string Description => string.IsNullOrWhiteSpace(Task.Description) ? Task.Title : Task.Description!;
    public bool IsCompleted => WorkBoard.IsCompleted(Task);
    public bool IsOpen => !IsCompleted;
    public bool IsOverdue => !IsCompleted && Task.DueAt is { } due && due.Date < DateTime.Today;
    public string Meta => $"#{Task.Id} · {Task.Source} · {Task.EstimatedMinutes} min" +
                          (IsCompleted && Task.CompletedAt is { } done ? $" · completed {done:d MMM}" : "");
    public bool HasDependencies => Item.Dependencies.Count > 0;
    public string DependencyText => string.Join("\n", Item.Dependencies.Select(d => d.Line));
    public bool HasBlocker => Item.Dependencies.Any(d => d.IsBlocker);

    [ObservableProperty] private bool selected;
    [ObservableProperty] private string status = "";
    [ObservableProperty] private string priority = "";
    [ObservableProperty] private DateTime? dueAt;
    [ObservableProperty] private string owner = "";
    [ObservableProperty] private string blockingReason = "";
    [ObservableProperty] private string waitingOn = "";
    [ObservableProperty] private DateTime? followUpAt;
    [ObservableProperty] private DateTime? actionableFrom;
    /// <summary>Prerequisite task numbers, comma-separated ("12, 34").</summary>
    [ObservableProperty] private string dependsOnText = "";

    partial void OnBlockingReasonChanged(string value) => Save();
    partial void OnWaitingOnChanged(string value) => Save();
    partial void OnFollowUpAtChanged(DateTime? value) => Save();
    partial void OnActionableFromChanged(DateTime? value) => Save();
    partial void OnDependsOnTextChanged(string value) => Save();
    partial void OnStatusChanged(string value) => Save();
    partial void OnPriorityChanged(string value) => Save();
    partial void OnDueAtChanged(DateTime? value) => Save();
    partial void OnOwnerChanged(string value) => Save();
    // A dropdown can briefly report no selection while the list refreshes: never save an empty status or priority.
    private void Save() { if (_ready && !string.IsNullOrWhiteSpace(Status) && !string.IsNullOrWhiteSpace(Priority)) _ = _save(this); }
}

public sealed partial class WorkProjectGroup : ObservableObject
{
    public WorkProjectGroup(WorkBoardProject board, IEnumerable<WorkTaskRow> rows, bool expanded)
    {
        Board = board;
        Rows = new(rows);
        IsExpanded = expanded;
    }

    public WorkBoardProject Board { get; }
    public NekomataProject? Project => Board.Project;
    public long Key => Board.ProjectKey;
    public string Name => Board.Name;
    public ObservableCollection<WorkTaskRow> Rows { get; }
    public bool HasRows => Rows.Count > 0;
    public string Counts => $"{Board.ActionableCount} actionable · {Board.OpenCount - Board.ActionableCount} waiting or blocked · {Board.OnHoldCount} on hold · {Board.CompletedCount} done" +
                           (Rows.Count != Board.OpenCount + Board.OnHoldCount + Board.CompletedCount ? $" · {Rows.Count} shown" : "");
    public string Status => Project is null ? "" : $"{Project.Status.ToUpperInvariant()} · {Project.Priority} · {Project.ProgressPercent}%" +
                                                  (Project.DueAt is { } due ? $" · due {due:d MMM yyyy}" : "") + (Project.AtRisk ? " · AT RISK" : "");
    public string Details
    {
        get
        {
            if (Project is null) return "Tasks that don't belong to a project.";
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(Project.Description)) lines.Add(Project.Description!.Trim());
            if (!string.IsNullOrWhiteSpace(Project.NextAction)) lines.Add($"Next action: {Project.NextAction!.Trim()}");
            if (Project.EstimatedRemainingMinutes > 0) lines.Add($"Estimated remaining: {Project.EstimatedRemainingMinutes / 60.0:0.#} h");
            if (Project.RequiresChangeControl || Project.RequiresEcsv)
                lines.Add($"Needs {string.Join(" and ", new[] { Project.RequiresChangeControl ? "change control" : "", Project.RequiresEcsv ? "ECSV" : "" }.Where(s => s.Length > 0))}");
            lines.AddRange(Board.Dependencies.Select(d => d.Line));
            return lines.Count == 0 ? "No further details recorded." : string.Join("\n", lines);
        }
    }

    [ObservableProperty] private bool isExpanded;
}

/// <summary>
/// The projects and tasks window: every project and task from the authoritative stores, filterable, with direct
/// editing, completion and reopening, and bulk completion. Every change goes through <see cref="WorkItemService"/>
/// and is followed by a reload and a workspace refresh, so Home, Autopilot and the web see it at once.
/// </summary>
public sealed partial class WorkManagementViewModel(WorkItemService service, IWorkspaceCoordinator workspace) : ObservableObject
{
    /// <summary>The user's own name as tasks record it (set from the profile when the window opens).</summary>
    public static string Me { get; set; } = "Me";
    private WorkBoardData? _data;
    private readonly Dictionary<long, bool> _expanded = new();
    private bool _saving;
    private bool _loading;

    public ObservableCollection<WorkProjectGroup> Groups { get; } = [];
    public ObservableCollection<string> Owners { get; } = [];
    /// <summary>Names to pick as a task's owner (the user first, then everyone already owning a task).</summary>
    public ObservableCollection<string> OwnerNames { get; } = [];
    public ObservableCollection<WorkProjectChoice> ProjectChoices { get; } = [];
    public IReadOnlyList<string> StatusFilters => WorkBoard.StatusFilters;
    public IReadOnlyList<string> TaskStatuses => WorkBoard.TaskStatuses;
    public IReadOnlyList<string> Priorities => WorkBoard.Priorities;

    [ObservableProperty] private string statusFilter = WorkBoard.NotCompleted;
    [ObservableProperty] private string ownerFilter = WorkBoard.AnyOwner;
    [ObservableProperty] private WorkProjectChoice? projectFilter;
    [ObservableProperty] private string search = "";
    [ObservableProperty] private string message = "Loading projects and tasks…";
    [ObservableProperty] private bool busy;
    [ObservableProperty] private int selectedCount;

    partial void OnStatusFilterChanged(string value) => Rebuild();
    partial void OnOwnerFilterChanged(string value) => Rebuild();
    partial void OnProjectFilterChanged(WorkProjectChoice? value) => Rebuild();
    partial void OnSearchChanged(string value) => Rebuild();

    public async Task LoadAsync()
    {
        Busy = true;
        try
        {
            _data = await service.LoadAsync();
            var owner = OwnerFilter ?? WorkBoard.AnyOwner;
            var project = ProjectFilter?.Id;
            _loading = true; // clearing the lists makes the combo boxes reset their selection; don't rebuild meanwhile
            Owners.Clear();
            foreach (var o in WorkBoard.Owners(_data.Tasks, Me)) Owners.Add(o);
            OwnerNames.Clear();
            foreach (var o in new[] { Me }.Concat(Owners.Skip(3))) OwnerNames.Add(o);
            if (!Owners.Contains(owner)) owner = WorkBoard.AnyOwner;
            ProjectChoices.Clear();
            ProjectChoices.Add(new(null, "All projects"));
            ProjectChoices.Add(new(0, "No project"));
            foreach (var p in _data.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) ProjectChoices.Add(new(p.Id, p.Name));
            try
            {
                OwnerFilter = owner;
                ProjectFilter = ProjectChoices.FirstOrDefault(c => c.Id == project) ?? ProjectChoices[0];
            }
            finally { _loading = false; }
            Rebuild();
            Message = $"{_data.Tasks.Count} tasks in {_data.Projects.Count} projects · read {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex) { Message = $"Couldn't load projects and tasks: {ex.GetBaseException().Message}"; }
        finally { Busy = false; _loading = false; }
    }

    private void Rebuild()
    {
        if (_data is null || _loading) return;
        foreach (var g in Groups) _expanded[g.Key] = g.IsExpanded;
        var filter = new WorkBoardFilter(StatusFilter ?? WorkBoard.NotCompleted, OwnerFilter ?? WorkBoard.AnyOwner, ProjectFilter?.Id, Search ?? "");
        var board = WorkBoard.Build(_data.Tasks, _data.Projects, _data.Loops, filter, Me);
        Groups.Clear();
        foreach (var project in board)
        {
            var rows = project.Tasks.Select(t => new WorkTaskRow(t, SaveRowAsync)).ToList();
            foreach (var row in rows) row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(WorkTaskRow.Selected)) CountSelected(); };
            Groups.Add(new WorkProjectGroup(project, rows, _expanded.GetValueOrDefault(project.ProjectKey, rows.Count > 0 && rows.Count <= 25)));
        }
        CountSelected();
    }

    private void CountSelected() => SelectedCount = Groups.Sum(g => g.Rows.Count(r => r.Selected));

    private async Task SaveRowAsync(WorkTaskRow row)
    {
        if (_saving) return;
        _saving = true;
        try
        {
            // A state that needs more (Blocked needs a reason, waiting needs who, Future a start date) waits for it rather
            // than failing: the row keeps the choice and saves once the field is filled in.
            if (row.Status != WorkStates.Completed &&
                TaskActionability.ValidateTransition(row.Status, row.BlockingReason, row.WaitingOn, row.ActionableFrom) is { } needed)
            {
                Message = $"'{row.Title}': {needed} It saves when that's filled in.";
                return;
            }
            if (ParseIds(row.DependsOnText) is not { } dependsOn)
            {
                Message = $"'{row.Title}': prerequisites are task numbers separated by commas, such as 12, 34.";
                return;
            }
            var saved = await service.UpdateAsync(row.Id, new WorkTaskEdit(row.Status, row.Priority, row.DueAt, row.Owner,
                new WorkActionabilityEdit(row.BlockingReason, row.WaitingOn, row.FollowUpAt, row.ActionableFrom, dependsOn)));
            await AfterChangeAsync(saved is null ? $"'{row.Title}' no longer exists." : $"Saved '{row.Title}'.");
        }
        catch (WorkEditRejectedException rejected)
        {
            Message = $"Didn't save '{row.Title}': {rejected.Message} Nothing was changed.";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = $"Couldn't save '{row.Title}': {ex.GetBaseException().Message}. Nothing was changed.";
            await LoadAsync();
        }
        finally { _saving = false; }
    }

    /// <summary>"#12, 34" → [12, 34]; null when something isn't a task number.</summary>
    internal static IReadOnlyList<long>? ParseIds(string? text)
    {
        var ids = new List<long>();
        foreach (var part in (text ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part.TrimStart('#'), out var id) || id <= 0) return null;
            ids.Add(id);
        }
        return ids.Distinct().ToList();
    }

    /// <summary>The blocker is resolved: back to Ready, with the blocker, waiting-on and follow-up cleared (the previous
    /// values stay in the change history). Prerequisites are left alone; they clear when those tasks are completed.</summary>
    [RelayCommand]
    private void ResolveAndResume(WorkTaskRow? row)
    {
        if (row is null || row.IsCompleted) return;
        row.Batch(() =>
        {
            row.BlockingReason = "";
            row.WaitingOn = "";
            row.FollowUpAt = null;
            if (row.ActionableFrom is { } from && from.Date > DateTime.Today) row.ActionableFrom = null;
            row.Status = WorkStates.Ready;
        });
    }

    private async Task AfterChangeAsync(string done)
    {
        await LoadAsync();
        try { await workspace.RefreshAsync(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Workspace refresh after a task change failed: {ex.Message}"); }
        Message = $"{done} · {DateTime.Now:HH:mm:ss}";
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private async Task CompleteAsync(WorkTaskRow? row)
    {
        if (row is null || row.IsCompleted) return;
        try { await service.CompleteAsync(row.Id); await AfterChangeAsync($"Completed '{row.Title}'."); }
        catch (Exception ex) { Message = $"Couldn't complete '{row.Title}': {ex.GetBaseException().Message}"; }
    }

    [RelayCommand]
    private async Task ReopenAsync(WorkTaskRow? row)
    {
        if (row is null || !row.IsCompleted) return;
        try { await service.ReopenAsync(row.Id); await AfterChangeAsync($"Reopened '{row.Title}'."); }
        catch (Exception ex) { Message = $"Couldn't reopen '{row.Title}': {ex.GetBaseException().Message}"; }
    }

    [RelayCommand]
    private async Task CompleteSelectedAsync()
    {
        var rows = Groups.SelectMany(g => g.Rows).Where(r => r.Selected && !r.IsCompleted).ToList();
        if (rows.Count == 0) { Message = "Select open tasks to complete first."; return; }
        var list = string.Join("\n", rows.Take(12).Select(r => $"• {r.Title}")) + (rows.Count > 12 ? $"\n…and {rows.Count - 12} more" : "");
        if (MessageBox.Show($"Complete {rows.Count} task{(rows.Count == 1 ? "" : "s")}?\n\n{list}", "Complete tasks",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            var done = await service.CompleteManyAsync(rows.Select(r => r.Id));
            await AfterChangeAsync($"Completed {done} task{(done == 1 ? "" : "s")}.");
        }
        catch (Exception ex) { Message = $"Bulk completion stopped: {ex.GetBaseException().Message}"; await LoadAsync(); }
    }

    [RelayCommand]
    private void ClearSelection() { foreach (var r in Groups.SelectMany(g => g.Rows)) r.Selected = false; }

    [RelayCommand]
    private void ExpandAll() { foreach (var g in Groups) g.IsExpanded = true; }

    [RelayCommand]
    private void CollapseAll() { foreach (var g in Groups) g.IsExpanded = false; }
}
