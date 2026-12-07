using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nekomata.Core.Planning;

namespace Nekomata.UI.ViewModels;

/// <summary>A choice in one of the duty editor's dropdowns: what's stored and what the user sees.</summary>
public sealed record DutyOption(object Value, string Label);

/// <summary>The duty editor's dropdowns, in plain words.</summary>
public static class DutyOptions
{
    public static IReadOnlyList<DutyOption> Repeats { get; } =
    [
        new("weekly", "Every week"), new("monthly", "Every month"), new("quarterly", "Every quarter"),
        new("yearly", "Every year"), new("days", "Every so many days")
    ];
    public static IReadOnlyList<DutyOption> Weekdays { get; } =
        [.. Enumerable.Range(1, 7).Select(d => new DutyOption(d, ((DayOfWeek)(d % 7)).ToString()))];
    public static IReadOnlyList<DutyOption> DaysOfMonth { get; } =
        [.. Enumerable.Range(1, 30).Select(d => new DutyOption(d, DutySchedule.Ordinal(d))), new(31, "Last day of the month")];
    public static IReadOnlyList<DutyOption> Months { get; } =
        [.. Enumerable.Range(1, 12).Select(m => new DutyOption(m, new DateTime(2025, m, 1).ToString("MMMM", System.Globalization.CultureInfo.InvariantCulture)))];
    public static IReadOnlyList<DutyOption> QuarterMonths { get; } =
        [.. Enumerable.Range(1, 3).Select(m => new DutyOption(m, $"{DutySchedule.Ordinal(m)} month ({DutySchedule.QuarterMonths(m)})"))];
    public static IReadOnlyList<DutyOption> Evidence { get; } =
    [
        new("", "I tick it off myself"), new("estate", "The device estate report"), new("security", "The security pulse"),
        new("compliance", "The compliance pack"), new("leavers", "The leaver audit"), new("backups", "A backup restore-test note"),
        new("firewalls", "A firewall review note"), new("malware", "A malware check")
    ];
}

public sealed partial class DutyRow : ObservableObject
{
    private static readonly System.Windows.Media.Brush Overdue = Frozen("#FF5A72");
    private static readonly System.Windows.Media.Brush Soon = Frozen("#F2B84B");
    private static readonly System.Windows.Media.Brush Fine = Frozen("#6EE7B7");
    private static readonly System.Windows.Media.Brush Paused = Frozen("#6F6C8F");

    public Duty Model { get; }
    public DutyRow(Duty model) { Model = model; }
    public string Name { get => Model.Name; set { Model.Name = value ?? ""; OnPropertyChanged(); Refresh(); } }
    public string Frequency
    {
        get => Model.Frequency;
        set
        {
            Model.Frequency = (value ?? "monthly").Trim().ToLowerInvariant();
            // Keep the other fields meaningful for the new frequency, so the dropdowns never show blank.
            if (Model.Frequency == "weekly" && Model.Day is < 1 or > 7) Model.Day = 1;
            if (Model.Frequency is "monthly" or "quarterly" or "yearly" && Model.Day is < 1 or > 31) Model.Day = 1;
            if (Model.Frequency == "quarterly" && Model.Month is < 1 or > 3) Model.Month = 1;
            if (Model.Frequency == "yearly" && Model.Month is < 1 or > 12) Model.Month = 1;
            if (Model.Frequency == "days" && Model.EveryDays < 1) Model.EveryDays = 30;
            OnPropertyChanged(); OnPropertyChanged(nameof(Day)); OnPropertyChanged(nameof(Month)); Refresh();
        }
    }
    public int Day { get => Model.Day; set { Model.Day = value; OnPropertyChanged(); Refresh(); } }
    public int Month { get => Model.Month; set { Model.Month = value; OnPropertyChanged(); Refresh(); } }
    public int EveryDays { get => Model.EveryDays; set { Model.EveryDays = Math.Max(1, value); OnPropertyChanged(); Refresh(); } }
    public int LeadDays { get => Model.LeadDays; set { Model.LeadDays = Math.Max(0, value); OnPropertyChanged(); Refresh(); } }
    public string Evidence { get => Model.Evidence; set { Model.Evidence = value ?? ""; OnPropertyChanged(); Refresh(); } }
    public string Notes { get => Model.Notes; set { Model.Notes = value ?? ""; OnPropertyChanged(); } }
    public bool Enabled { get => Model.Enabled; set { Model.Enabled = value; OnPropertyChanged(); Refresh(); } }
    /// <summary>Editable: empty for a new duty; an earlier date shows one that was missed.</summary>
    public DateTime? LastDone { get => Model.LastDone; set { Model.LastDone = value?.Date; OnPropertyChanged(); Refresh(); } }

    private string Kind => Model.Frequency.ToLowerInvariant();
    public bool IsWeekly => Kind == "weekly";
    public bool IsQuarterly => Kind == "quarterly";
    public bool IsYearly => Kind == "yearly";
    public bool IsDays => Kind == "days";
    public bool ShowsDayOfMonth => Kind is "monthly" or "quarterly" or "yearly";

    private DateTime Due => DutySchedule.NextDue(Model, DateTime.Today);
    private int DaysToGo => (Due - DateTime.Today).Days;
    public bool IsOverdue => Enabled && DaysToGo < 0;

    public string LastDoneText => Model.LastDone is { } d ? d.ToString("d MMM yyyy") : "never";
    public string NextDueText => Due < DateTime.Today ? $"OVERDUE {Due:d MMM}" : Due.ToString("ddd d MMM yyyy");
    public string Schedule => DutySchedule.Describe(Model);
    public string ScheduleSentence => Schedule.Length == 0 ? "" : char.ToUpperInvariant(Schedule[0]) + Schedule[1..];
    public string DueWhen => !Enabled ? "Paused" : DaysToGo switch
    {
        < -1 => $"Overdue by {-DaysToGo} days",
        -1 => "Overdue by a day",
        0 => "Due today",
        1 => "Due tomorrow",
        < 14 => $"In {DaysToGo} days",
        _ => $"In {(int)Math.Round(DaysToGo / 7.0)} weeks"
    };
    public string DueDate => Due.ToString("ddd d MMM yyyy");
    public System.Windows.Media.Brush StatusBrush => !Enabled ? Paused : DaysToGo < 0 ? Overdue : DaysToGo <= Math.Max(0, Model.LeadDays) ? Soon : Fine;
    public double CardOpacity => Enabled ? 1 : 0.55;
    /// <summary>The line under the editor: when it's next due, the warning and how it gets ticked off.</summary>
    public string NextLine =>
        (!Enabled ? "Paused. Tick Active to start it again." : $"Next due {Due:dddd d MMMM yyyy} ({DueWhen.ToLowerInvariant()}).") +
        (Model.LeadDays > 0 ? $" Guardian reminds you {Model.LeadDays} day{(Model.LeadDays == 1 ? "" : "s")} before." : "") +
        (Model.Evidence.Length > 0 ? $" Ticked off automatically by {DutyOptions.Evidence.FirstOrDefault(e => (string)e.Value == Model.Evidence)?.Label.ToLowerInvariant() ?? Model.Evidence}." : "") +
        $" Last done: {LastDoneText}.";
    public string EvidenceHint => Model.Evidence.Length == 0 ? "" : "Auto";

    public void Refresh()
    {
        foreach (var name in new[] { nameof(NextDueText), nameof(Schedule), nameof(ScheduleSentence), nameof(LastDoneText), nameof(DueWhen),
                     nameof(DueDate), nameof(StatusBrush), nameof(CardOpacity), nameof(NextLine), nameof(IsWeekly), nameof(IsQuarterly),
                     nameof(IsYearly), nameof(IsDays), nameof(ShowsDayOfMonth), nameof(IsOverdue), nameof(EvidenceHint) })
            OnPropertyChanged(name);
    }

    private static System.Windows.Media.Brush Frozen(string hex)
    {
        var brush = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed partial class ObjectiveRow : ObservableObject
{
    public Objective Model { get; }
    public ObjectiveRow(Objective model) { Model = model; }
    public string Title { get => Model.Title; set { Model.Title = value ?? ""; OnPropertyChanged(); } }
    public string Measure { get => Model.Measure; set { Model.Measure = value ?? ""; OnPropertyChanged(); } }
    public string DueText
    {
        get => Model.Due?.ToString("d MMM yyyy") ?? "";
        set { Model.Due = DateTime.TryParse(value, out var d) ? d.Date : null; OnPropertyChanged(); }
    }
    public int Progress { get => Model.Progress; set { Model.Progress = Math.Clamp(value, 0, 100); OnPropertyChanged(); } }
    public bool Active { get => Model.Active; set { Model.Active = value; OnPropertyChanged(); } }
    public string EvidenceText => Model.Evidence.Count == 0 ? "none yet" :
        $"{Model.Evidence.Count} · latest {Model.Evidence.Max(e => e.At):d MMM}: {Model.Evidence.OrderByDescending(e => e.At).First().Text}";
    public void Refresh() => OnPropertyChanged(nameof(EvidenceText));
}

/// <summary>The Planner window: duties, objectives and where the time goes.</summary>
public sealed partial class PlannerViewModel : ObservableObject
{
    private readonly MainViewModel.PlannerHost _host;

    public PlannerViewModel(MainViewModel.PlannerHost host)
    {
        _host = host;
        RefreshDuties();
        RefreshObjectives();
        RefreshTime();
    }

    public ObservableCollection<DutyRow> Duties { get; } = [];
    public ObservableCollection<ObjectiveRow> Objectives { get; } = [];
    public IReadOnlyList<string> Frequencies { get; } = ["weekly", "monthly", "quarterly", "yearly", "days"];

    [ObservableProperty] private DutyRow? selectedDuty;
    [ObservableProperty] private string dutySummary = "";

    public bool HasSelectedDuty => SelectedDuty is not null;
    partial void OnSelectedDutyChanged(DutyRow? value) => OnPropertyChanged(nameof(HasSelectedDuty));

    /// <summary>The line above the list: how many, how many overdue, and what's next.</summary>
    private void UpdateDutySummary()
    {
        var active = Duties.Where(d => d.Enabled).ToList();
        var overdue = active.Count(d => d.IsOverdue);
        var next = active.Where(d => !d.IsOverdue).OrderBy(d => DutySchedule.NextDue(d.Model, DateTime.Today)).FirstOrDefault();
        DutySummary = Duties.Count == 0 ? "No duties yet. ADD DUTY to set one up."
            : $"{Duties.Count} dut{(Duties.Count == 1 ? "y" : "ies")} · " +
              (overdue == 0 ? "nothing overdue" : $"{overdue} overdue") +
              (next is null ? "" : $" · next up: {next.Name}, {DutySchedule.NextDue(next.Model, DateTime.Today):ddd d MMM}");
    }

    private void Watch(DutyRow row) => row.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName is nameof(DutyRow.Name) or nameof(DutyRow.Enabled) or nameof(DutyRow.DueDate)) UpdateDutySummary();
    };
    [ObservableProperty] private ObjectiveRow? selectedObjective;
    [ObservableProperty] private int selectedTab;
    [ObservableProperty] private string status = "";
    [ObservableProperty] private string timeToday = "";
    [ObservableProperty] private string timeWeek = "";
    [ObservableProperty] private string timeLastWeek = "";
    [ObservableProperty] private string timeHeadline = "";

    public void RefreshDuties()
    {
        var keep = SelectedDuty?.Model;
        Duties.Clear();
        // Active duties first, soonest due at the top; paused ones at the bottom.
        foreach (var d in _host.Duties().OrderBy(d => d.Enabled ? 0 : 1).ThenBy(d => DutySchedule.NextDue(d, DateTime.Today)))
        {
            var row = new DutyRow(d);
            Watch(row);
            Duties.Add(row);
        }
        SelectedDuty = Duties.FirstOrDefault(r => ReferenceEquals(r.Model, keep)) ?? Duties.FirstOrDefault();
        UpdateDutySummary();
    }

    public void RefreshObjectives()
    {
        var keep = SelectedObjective?.Model;
        Objectives.Clear();
        foreach (var o in _host.Objectives()) Objectives.Add(new ObjectiveRow(o));
        SelectedObjective = Objectives.FirstOrDefault(r => ReferenceEquals(r.Model, keep));
    }

    public void RefreshTime()
    {
        var (today, week, lastWeek, headline) = _host.TimeSummaries();
        TimeToday = today; TimeWeek = week; TimeLastWeek = lastWeek; TimeHeadline = headline;
    }

    [RelayCommand]
    private void SaveAll()
    {
        _host.SaveAll();
        foreach (var d in Duties) d.Refresh();
        UpdateDutySummary();
        Status = $"Saved {DateTime.Now:HH:mm}.";
    }

    [RelayCommand]
    private void AddDuty()
    {
        var duty = new Duty { Name = "New duty", Frequency = "monthly", Day = 1 };
        _host.Duties().Add(duty);
        var row = new DutyRow(duty);
        Watch(row);
        Duties.Insert(0, row);
        SelectedDuty = row;
        UpdateDutySummary();
        Status = "New duty added at the top. Name it and set when it repeats on the right, then Save.";
    }

    [RelayCommand]
    private void DutyDone(DutyRow? row)
    {
        row ??= SelectedDuty;
        if (row is null) return;
        _host.MarkDutyDone(row.Model);
        row.Refresh();
        UpdateDutySummary();
        Status = $"Ticked off: {row.Name}. Next due {row.NextDueText}.";
    }

    [RelayCommand]
    private void RemoveDuty()
    {
        if (SelectedDuty is not { } row) return;
        _host.Duties().Remove(row.Model);
        Duties.Remove(row);
        SelectedDuty = Duties.FirstOrDefault();
        UpdateDutySummary();
        _host.SaveAll();
        Status = $"Removed {row.Name}.";
    }

    [RelayCommand]
    private void AddObjective()
    {
        var objective = new Objective { Title = "New objective" };
        _host.Objectives().Add(objective);
        var row = new ObjectiveRow(objective);
        Objectives.Insert(0, row);
        SelectedObjective = row;
        Status = "New objective added. Give it a title, measure and due date, then Save.";
    }

    [RelayCommand]
    private void RemoveObjective()
    {
        if (SelectedObjective is not { } row) return;
        _host.Objectives().Remove(row.Model);
        Objectives.Remove(row);
        _host.SaveAll();
        Status = $"Removed {row.Title}.";
    }

    [RelayCommand]
    private async Task LinkObjectivesAsync()
    {
        _host.SaveAll();
        Status = "Linking recent work to your objectives…";
        await _host.LinkObjectives();
        RefreshObjectives();
        Status = $"Linked at {DateTime.Now:HH:mm}.";
    }

    [RelayCommand]
    private async Task ExportObjectivesAsync()
    {
        _host.SaveAll();
        await _host.ExportObjectives();
        Status = "Opened in Word.";
    }
}
