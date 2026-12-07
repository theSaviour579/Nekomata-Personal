using Nekomata.Core.Missions.Candidates;
using Nekomata.Core.Missions.Scoring;
using Nekomata.Core.Planning;
using Nekomata.Core.Workspace;
using Nekomata.Integrations.MicrosoftGraph.Models;
using Nekomata.Models.Missions;
using Nekomata.Models.Planning;
using Nekomata.Models.Tasks;
using Nekomata.Models.Workspace;
using Xunit;

namespace Nekomata.Tests;

/// <summary>The weekly plan: a working week of Mon 7 to Fri 11 December 2026, 08:00 to 16:30 with lunch 12:00 to 13:00.</summary>
public sealed class WeeklyAllocationTests
{
    private static readonly WorkingDaySettings Hours = new();
    private static DateTimeOffset At(int day, int hour, int minute = 0)
    {
        var local = new DateTime(2026, 12, day, hour, minute, 0);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }
    private static readonly DateTimeOffset MondayMorning = At(7, 8);
    private static IReadOnlyList<WorkingWindow> Week(DateTimeOffset? now = null) => WeeklyPlanning.WorkingWeek(now ?? MondayMorning, Hours);

    private static CalendarEvent Meeting(string subject, DateTimeOffset start, DateTimeOffset end) =>
        new() { Id = Guid.NewGuid().ToString("N"), Subject = subject, Start = start, End = end, Attendees = ["sam@example.test"], ShowAs = "busy" };
    private static CalendarEvent Course(int day) =>
        new() { Id = "course", Subject = "ITIL course", Start = At(day, 0), End = At(day + 1, 0), IsAllDay = true, ShowAs = "busy" };
    private static CalendarEvent FocusBlock(string subject, DateTimeOffset start, DateTimeOffset end, long taskId) =>
        new() { Id = Guid.NewGuid().ToString("N"), Subject = subject, Start = start, End = end, BodyPreview = $"NEKOMATA:TASK:{taskId}" };

    private static WeeklyWorkItem Work(long id, string title, int minutes, double score, long? project = null, DateTime? due = null,
        DateOnly? from = null) => new($"task:{id}", id, project, title, minutes, score, due, from, false, $"ranked {score}");
    private static WeeklyWorkItem FollowUp(long id, string title) =>
        new($"task-followup:{id}", null, null, title, 10, 60, null, null, true, "Follow-up due.");

    private static readonly CalendarEvent[] RealisticMeetings =
    [
        Meeting("Weekly IT meeting", At(7, 9), At(7, 10)),
        Meeting("Supplier review", At(8, 13), At(8, 15)),
        Course(9),
        Meeting("Board prep", At(10, 10), At(10, 11)),
    ];

    private static void AssertSound(WeeklyPlan plan, IReadOnlyList<CalendarEvent> calendar)
    {
        foreach (var b in plan.Blocks)
        {
            var day = Week().Single(d => d.Day == DateOnly.FromDateTime(b.Start.LocalDateTime));
            Assert.True(b.Start >= day.Start && b.End <= day.End, $"{b.Title} is outside working hours");
            Assert.False(b.Start < day.LunchStart!.Value + day.Lunch && b.End > day.LunchStart, $"{b.Title} is over lunch");
            Assert.DoesNotContain(calendar, e => !e.IsNekomataManaged && (e.IsAllDay ? DateOnly.FromDateTime(e.Start.LocalDateTime) == day.Day
                : e.Start < b.End && e.End > b.Start));
            Assert.DoesNotContain(plan.Blocks, o => o != b && o.Start < b.End && o.End > b.Start);
        }
        foreach (var d in plan.Days)
            Assert.True(d.PlannedMinutes + d.ExistingFocusMinutes <= d.WorkingMinutes - d.MeetingMinutes - d.ReactiveMinutes,
                $"{d.Day} uses the reactive reserve");
    }

    [Fact]
    public void A_realistic_week_respects_meetings_lunch_a_course_and_the_reactive_reserve()
    {
        WeeklyWorkItem[] work = [Work(1, "Mail migration cutover plan", 300, 90, 10), Work(2, "Licence true-up", 120, 70, 20), FollowUp(3, "Follow up with Softcat: renewal")];
        var plan = WeeklyAllocationPlanner.Plan(Week(), RealisticMeetings, work, new WeeklyPlanOptions(), MondayMorning);

        AssertSound(plan, RealisticMeetings);
        Assert.DoesNotContain(plan.Blocks, b => b.Start.LocalDateTime.Date == new DateTime(2026, 12, 9));   // the course day
        var monday = plan.Days.Single(d => d.Day == new DateOnly(2026, 12, 7));
        Assert.Equal((450, 65, 96), (monday.WorkingMinutes, monday.MeetingMinutes, monday.ReactiveMinutes)); // 25% of 385
        Assert.Equal(300, plan.Blocks.Where(b => b.TaskId == 1).Sum(b => b.Minutes));
        Assert.Equal(120, plan.Blocks.Where(b => b.TaskId == 2).Sum(b => b.Minutes));
        Assert.Single(plan.Blocks, b => b.Key == "task-followup:3" && b.Minutes == 10 && b.TaskId is null);
        Assert.Empty(plan.Unscheduled);
        Assert.StartsWith("Mail migration cutover plan", plan.Priorities[0]);
    }

    [Fact]
    public void Large_tasks_become_meaningful_focus_blocks_and_continue_the_same_work()
    {
        var plan = WeeklyAllocationPlanner.Plan(Week(), [], [Work(1, "Intune baseline", 600, 90, 10)], new WeeklyPlanOptions(), MondayMorning);
        var blocks = plan.Blocks.Where(b => b.TaskId == 1).ToList();
        Assert.Equal(600, blocks.Sum(b => b.Minutes));
        Assert.All(blocks, b => Assert.InRange(b.Minutes, 30, 90));
        Assert.All(blocks, b => Assert.Equal(blocks.Count, b.Parts));
        Assert.All(plan.Days, d => Assert.True(blocks.Where(b => DateOnly.FromDateTime(b.Start.LocalDateTime) == d.Day).Sum(b => b.Minutes) <= 180));
        Assert.Equal(Enumerable.Range(1, blocks.Count), blocks.OrderBy(b => b.Start).Select(b => b.Part));
        Assert.EndsWith($"(1/{blocks.Count})", blocks.OrderBy(b => b.Start).First().Label);
    }

    [Theory]
    [InlineData(300, 90, 1000, 90)]
    [InlineData(100, 90, 1000, 70)]   // never leaves a 10-minute fragment
    [InlineData(20, 90, 1000, 20)]    // small work goes in whole
    [InlineData(300, 90, 40, 40)]
    [InlineData(300, 90, 20, 0)]      // too small a gap
    public void Chunks_avoid_fragments(int remaining, int maximum, int room, int expected) =>
        Assert.Equal(expected, WeeklyAllocationPlanner.Chunk(remaining, 30, maximum, room));

    [Fact]
    public void Neighbouring_blocks_stay_with_the_same_project_where_the_ranking_allows()
    {
        var oneDay = Week().Take(1).ToList();
        WeeklyWorkItem[] work = [Work(1, "A1", 60, 90, project: 1), Work(2, "B1", 60, 85, project: 2), Work(3, "A2", 60, 80, project: 1)];
        var plan = WeeklyAllocationPlanner.Plan(oneDay, [], work, new WeeklyPlanOptions(), MondayMorning);
        Assert.Equal(new long?[] { 1, 3, 2 }, plan.Blocks.OrderBy(b => b.Start).Select(b => b.TaskId));
    }

    [Fact]
    public void Work_already_in_the_calendar_is_never_allocated_twice()
    {
        CalendarEvent[] calendar = [FocusBlock("Mail migration (Task #1)", At(8, 9), At(8, 10, 30), 1), FocusBlock("Licence true-up", At(8, 10, 30), At(8, 12), 2)];
        WeeklyWorkItem[] work = [Work(1, "Mail migration", 300, 90), Work(2, "Licence true-up", 90, 80)];
        var plan = WeeklyAllocationPlanner.Plan(Week(), calendar, work, new WeeklyPlanOptions(), MondayMorning);

        Assert.Equal(210, plan.Blocks.Where(b => b.TaskId == 1).Sum(b => b.Minutes));    // 300 less the 90 already booked
        Assert.DoesNotContain(plan.Blocks, b => b.TaskId == 2);
        Assert.Contains(plan.Unscheduled, u => u.Key == "task:2" && u.Reason.StartsWith("Already in your calendar"));
        Assert.Contains("plus 1h 30m already booked", plan.Priorities[0]);
        AssertSound(plan, calendar);
        Assert.DoesNotContain(plan.Blocks, b => calendar.Any(e => e.Start < b.End && e.End > b.Start));
    }

    [Fact]
    public void When_work_exceeds_capacity_the_reserve_holds_and_the_rest_is_explained()
    {
        WeeklyWorkItem[] work = [Work(1, "Big project", 3000, 90, due: new DateTime(2026, 12, 9)), Work(2, "Smaller", 600, 50)];
        var plan = WeeklyAllocationPlanner.Plan(Week(), RealisticMeetings, work, new WeeklyPlanOptions(), MondayMorning);

        AssertSound(plan, RealisticMeetings);
        var big = Assert.Single(plan.Unscheduled, u => u.Key == "task:1");
        Assert.StartsWith("At risk: due Wed 9 Dec.", big.Reason);
        Assert.Contains("25% reactive reserve", big.Reason);
        Assert.Contains(plan.Unscheduled, u => u.Key == "task:2");
        Assert.True(plan.Days.Sum(d => d.ReactiveMinutes) > 0);
    }

    [Fact]
    public void Configurable_reserve()
    {
        var none = WeeklyAllocationPlanner.Plan(Week().Take(1).ToList(), [], [Work(1, "A", 2000, 90)], new WeeklyPlanOptions { ReactivePercent = 0 }, MondayMorning);
        var half = WeeklyAllocationPlanner.Plan(Week().Take(1).ToList(), [], [Work(1, "A", 2000, 90)], new WeeklyPlanOptions { ReactivePercent = 50 }, MondayMorning);
        Assert.Equal((0, 225), (none.Days[0].ReactiveMinutes, half.Days[0].ReactiveMinutes));
        Assert.True(half.Days[0].PlannedMinutes <= 225);
    }

    [Fact]
    public void Earliest_start_dates_hold_work_back_until_its_day()
    {
        var plan = WeeklyAllocationPlanner.Plan(Week(), [], [Work(1, "Firewall change", 120, 90, from: new DateOnly(2026, 12, 10))], new WeeklyPlanOptions(), MondayMorning);
        Assert.All(plan.Blocks, b => Assert.True(b.Start.LocalDateTime.Date >= new DateTime(2026, 12, 10)));
        Assert.Equal(120, plan.Blocks.Sum(b => b.Minutes));
    }

    [Fact]
    public void The_plan_starts_from_now_and_moves_to_next_week_from_Friday_evening()
    {
        var wednesday = WeeklyPlanning.WorkingWeek(At(9, 14), Hours);
        Assert.Equal(new[] { 9, 10, 11 }, wednesday.Select(d => d.Day.Day));
        Assert.Equal(new[] { 14, 15, 16, 17, 18 }, WeeklyPlanning.WorkingWeek(At(11, 17), Hours).Select(d => d.Day.Day));
        var plan = WeeklyAllocationPlanner.Plan(wednesday, [], [Work(1, "A", 600, 90)], new WeeklyPlanOptions(), At(9, 14));
        Assert.All(plan.Blocks, b => Assert.True(b.Start >= At(9, 14)));
    }

    [Fact]
    public void A_short_notice_meeting_shows_which_focus_blocks_could_move_and_where()
    {
        CalendarEvent[] calendar = [FocusBlock("Licence true-up", At(8, 10), At(8, 11), 2), Meeting("Supplier review", At(8, 13), At(8, 15))];
        var moves = WeeklyAllocationPlanner.MovableFor(At(8, 10), At(8, 10, 30), Week(), calendar, new WeeklyPlanOptions(), MondayMorning);
        var move = Assert.Single(moves);                                          // the external meeting isn't offered
        Assert.Equal("Licence true-up", move.Title);
        Assert.NotNull(move.MoveTo);
        Assert.True(move.MoveTo >= At(8, 10, 30));
        Assert.False(move.MoveTo < At(8, 15, 5) && move.MoveTo!.Value.AddHours(1) > At(8, 13));   // not on the supplier review
    }

    [Fact]
    public void An_urgent_meeting_changes_the_plan_and_its_fingerprint()
    {
        WeeklyWorkItem[] work = [Work(1, "A", 600, 90)];
        var before = WeeklyAllocationPlanner.Plan(Week(), RealisticMeetings, work, new WeeklyPlanOptions(), MondayMorning);
        var again = WeeklyAllocationPlanner.Plan(Week(), RealisticMeetings, work, new WeeklyPlanOptions(), MondayMorning);
        Assert.Equal(before.Fingerprint, again.Fingerprint);
        var urgent = RealisticMeetings.Append(Meeting("Urgent: outage review", At(7, 10, 15), At(7, 11, 45))).ToList();
        var after = WeeklyAllocationPlanner.Plan(Week(), urgent, work, new WeeklyPlanOptions(), MondayMorning);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
        AssertSound(after, urgent);
    }

    [Fact]
    public void The_workspace_supplies_gated_ranked_work_owned_by_me_and_explains_the_rest()
    {
        var tasks = new List<NekomataTask>
        {
            new() { Id = 1, Title = "Mail migration", Status = "Open", Owner = "David", EstimatedMinutes = 120, Priority = "High" },
            new() { Id = 2, Title = "Sam's printer audit", Status = "Open", Owner = "Sam", EstimatedMinutes = 60 },
            new() { Id = 3, Title = "Licence renewal", Status = "Open", Owner = "David", WorkState = WorkStates.WaitingOnSupplier, WaitingOn = "Softcat",
                    FollowUpAt = MondayMorning.LocalDateTime.AddDays(-1), EstimatedMinutes = 60 },
            new() { Id = 4, Title = "Decommission server", Status = "Open", Owner = "David", EstimatedMinutes = 90,
                    Dependencies = [new() { TaskId = 4, DependsOnTaskId = 1, Title = "Mail migration", Status = "Open" }] },
            new() { Id = 5, Title = "Firewall change", Status = "Open", Owner = "David", EstimatedMinutes = 60, ActionableFrom = new DateTime(2026, 12, 10) },
        };
        var workspace = new NekomataWorkspace { Tasks = tasks };
        var candidates = new TaskMissionCandidateProvider { Now = () => MondayMorning.LocalDateTime }.GetCandidates(workspace).ToList();
        var scorer = new MissionCandidateScorer();
        candidates.ForEach(scorer.Score);
        workspace.RankedMissionCandidates = candidates.OrderByDescending(c => c.Score).ToList();

        var (work, excluded) = WeeklyPlanning.WorkFrom(workspace, Week(), "David");

        Assert.Contains(work, w => w.TaskId == 1);
        Assert.Contains(work, w => w.IsFollowUp && w.TaskId is null && w.Title.Contains("Softcat"));
        Assert.DoesNotContain(work, w => w.TaskId is 2 or 3 or 4);              // someone else's, waiting, dependent
        Assert.Contains(work, w => w.TaskId == 5 && w.EarliestDay == new DateOnly(2026, 12, 10));
        Assert.Contains(excluded, e => e.Title == "Sam's printer audit" && e.Reason.Contains("Owned by Sam"));
        Assert.Contains(excluded, e => e.Title == "Decommission server" && e.Reason.Contains("#1 Mail migration"));
        Assert.Contains(excluded, e => e.Title == "Licence renewal");

        var plan = WeeklyAllocationPlanner.Plan(Week(), RealisticMeetings, work, new WeeklyPlanOptions(), MondayMorning);
        Assert.DoesNotContain(plan.Blocks, b => b.TaskId is 3 or 4);            // the follow-up is planned; the waiting task isn't
        Assert.All(plan.Blocks.Where(b => b.TaskId == 5), b => Assert.True(b.Start.LocalDateTime.Date >= new DateTime(2026, 12, 10)));

        var proposal = WeeklyPlanning.ToProposal(plan, excluded, 25);
        Assert.Equal(WeeklyPlanning.ActionType, proposal.ActionType);
        Assert.Equal(plan.Blocks.Count, proposal.Changes.Count);
        Assert.All(proposal.Changes, c => Assert.Equal("CreateFocusBlock", c.Property));
        Assert.Contains("Recommended plan", proposal.Message);
        Assert.Contains("kept for reactive IT work (25%)", proposal.Message);
        Assert.Contains("Meetings are never moved", proposal.Message);
        Assert.Contains("Owned by Sam", proposal.Message);
    }

    [Fact]
    public void An_invite_on_a_focus_block_says_where_the_block_would_go()
    {
        var invite = Meeting("Quick call", At(8, 10), At(8, 10, 30));
        CalendarEvent[] calendar = [invite, FocusBlock("Licence true-up", At(8, 10), At(8, 11), 2)];
        var assessment = Nekomata.Core.Planning.InviteAssessor.Assess(invite, calendar, "david@example.test", Hours.StartTime, Hours.EndTime, MondayMorning);
        Assert.Contains(assessment.Reasons, r => r.StartsWith("It lands on a focus block") && r.Contains("'Licence true-up' to Tue"));
    }
}
