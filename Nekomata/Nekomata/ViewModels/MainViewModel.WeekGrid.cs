using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Nekomata.Integrations.MicrosoftGraph.Models;
using Nekomata.Models.Planning;

namespace Nekomata.UI.ViewModels;

public sealed record WeekGridBlock(double Top, double Height, string Title, string Time, Brush Fill, Brush Edge, Brush Text, bool Dashed);
public sealed record WeekGridDay(string Label, string Date, string Free, bool IsToday, IReadOnlyList<WeekGridBlock> Blocks, double NowTop, bool ShowNow);
public sealed record WeekGridHour(string Label, double Top);

// The calendar page's week planner, as in the design: the five working days side by side on an hour grid, with focus
// blocks (accent), meetings (cyan), own time (grey), the part of today already gone (hatched), the free stretch you are
// in now (amber), and a cyan line at now. Built from the same week of events as the home page's week ahead.
public partial class MainViewModel
{
    public const double WeekGridHourHeight = 48;
    public ObservableCollection<WeekGridDay> WeekGridDays { get; } = [];
    public ObservableCollection<WeekGridHour> WeekGridHours { get; } = [];
    [ObservableProperty] private double weekGridHeight = 480;
    [ObservableProperty] private string weekGridTitle = "";
    [ObservableProperty] private string weekGridMeetings = "";
    [ObservableProperty] private string weekGridFocus = "";
    [ObservableProperty] private string weekGridFree = "";

    private static Brush GridBrush(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    private static readonly Brush GridFocus = GridBrush("#7C5CFF"), GridMeet = GridBrush("#297CD3E6"), GridMeetEdge = GridBrush("#9938D3E6"),
        GridOwn = GridBrush("#24223F"), GridFree = GridBrush("#29F2B84B"), GridFreeEdge = GridBrush("#99F2B84B"), GridNone = GridBrush("#00000000"),
        GridWhite = GridBrush("#FFFFFF"), GridSoft = GridBrush("#C9C5E6"), GridCyanText = GridBrush("#D6F7FB"), GridAmberText = GridBrush("#FFF1D6"),
        GridMuted = GridBrush("#8F8CAD");
    private static readonly Brush GridPast = MakePast();

    private static Brush MakePast()
    {
        var brush = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(12, 12), MappingMode = BrushMappingMode.Absolute, SpreadMethod = GradientSpreadMethod.Repeat };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x16, 0x8F, 0x8C, 0xAD), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x16, 0x8F, 0x8C, 0xAD), 0.5));
        brush.GradientStops.Add(new GradientStop(Colors.Transparent, 0.5));
        brush.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        brush.Freeze();
        return brush;
    }

    private void BuildWeekGrid(IReadOnlyList<DateTime> days, WorkingDaySettings settings, DateTime now)
    {
        if (days.Count == 0) return;
        var firstHour = days.Min(d => settings.GetStart(d).Hour);
        var lastHour = days.Max(d => { var e = settings.GetEnd(d); return e.Minute > 0 ? e.Hour + 1 : e.Hour; });
        var events = _homeWeek.Where(e => !e.IsAllDay && !e.IsCancelled).ToList();
        foreach (var e in events)
        {
            firstHour = Math.Min(firstHour, Math.Max(6, e.Start.LocalDateTime.Hour));
            lastHour = Math.Max(lastHour, Math.Min(21, e.End.LocalDateTime.Minute > 0 ? e.End.LocalDateTime.Hour + 1 : e.End.LocalDateTime.Hour));
        }
        if (lastHour <= firstHour) lastHour = firstHour + 9;

        WeekGridHours.Clear();
        for (var h = firstHour; h < lastHour; h++) WeekGridHours.Add(new WeekGridHour(h.ToString("00"), (h - firstHour) * WeekGridHourHeight - 7));
        WeekGridHeight = (lastHour - firstHour) * WeekGridHourHeight;
        double Y(DateTime t, DateTime day) => Math.Clamp((t - day.AddHours(firstHour)).TotalHours, 0, lastHour - firstHour) * WeekGridHourHeight;

        double focusMinutes = 0, meetingMinutes = 0, freeMinutes = 0;
        WeekGridDays.Clear();
        foreach (var day in days)
        {
            var blocks = new List<WeekGridBlock>();
            var isToday = day == now.Date;
            var dayEvents = events.Where(e => e.Start.LocalDateTime < day.AddDays(1) && e.End.LocalDateTime > day)
                .OrderBy(e => e.Start).ToList();
            if (isToday && now > day.AddHours(firstHour))
            {
                var pastEnd = now < day.AddHours(lastHour) ? now : day.AddHours(lastHour);
                blocks.Add(new WeekGridBlock(0, Y(pastEnd, day), "", "", GridPast, GridNone, GridMuted, false));
            }
            foreach (var e in dayEvents)
            {
                var s = e.Start.LocalDateTime; var f = e.End.LocalDateTime;
                var kind = e.IsNekomataManaged ? "focus" : e.Attendees.Count > 0 ? "meet" : "own";
                var (fill, edge, text) = kind switch { "focus" => (GridFocus, GridNone, GridWhite), "meet" => (GridMeet, GridMeetEdge, GridCyanText), _ => (GridOwn, GridNone, GridSoft) };
                var top = Y(s, day); var height = Math.Max(18, Y(f, day) - top);
                blocks.Add(new WeekGridBlock(top, height, CleanCalendarObjectiveTitle(e.Subject), $"{s:HH:mm}–{f:HH:mm}", fill, edge, text, false));
                var minutes = (f - s).TotalMinutes;
                if (kind == "focus") focusMinutes += minutes; else if (kind == "meet") meetingMinutes += minutes;
            }
            var dayStart = settings.GetStart(day); var dayEnd = settings.GetEnd(day);
            var from = isToday && now > dayStart ? now : dayStart;
            var busy = dayEvents.Sum(e => Math.Max(0, ((e.End.LocalDateTime < dayEnd ? e.End.LocalDateTime : dayEnd) - (e.Start.LocalDateTime > from ? e.Start.LocalDateTime : from)).TotalMinutes));
            var free = Math.Max(0, (dayEnd - from).TotalMinutes - busy);
            freeMinutes += free;
            if (isToday && now >= dayStart && now < dayEnd)
            {
                var next = dayEvents.Where(e => e.Start.LocalDateTime > now).Select(e => e.Start.LocalDateTime).DefaultIfEmpty(dayEnd).Min();
                if (!dayEvents.Any(e => e.Start.LocalDateTime <= now && e.End.LocalDateTime > now) && next > now)
                    blocks.Add(new WeekGridBlock(Y(now, day), Math.Max(18, Y(next, day) - Y(now, day)), "Free", $"NOW–{next:HH:mm}", GridFree, GridFreeEdge, GridAmberText, false));
            }
            WeekGridDays.Add(new WeekGridDay(day.ToString("ddd"), day.ToString("d MMM").ToUpperInvariant(), $"{Hours(free)} FREE", isToday, blocks,
                isToday ? Y(now, day) : 0, isToday && now > day.AddHours(firstHour) && now < day.AddHours(lastHour)));
        }
        WeekGridTitle = $"WEEK PLANNER · {days[0]:d}–{days[^1]:d MMM}".ToUpperInvariant();
        WeekGridMeetings = Hours(meetingMinutes) + " MEETINGS";
        WeekGridFocus = Hours(focusMinutes);
        WeekGridFree = Hours(freeMinutes);

        static string Hours(double minutes) { var m = (int)Math.Round(minutes); return m < 60 ? $"{m}M" : $"{m / 60}H {m % 60:00}"; }
    }
}
