using Nekomata.Core.Guardian.Commands;
using Xunit;

namespace Nekomata.Tests;

// Wednesday 2 December 2026 throughout.
public sealed class ScheduleRequestTests
{
    private static readonly DateTime Today = new(2026, 12, 2);

    [Theory]
    [InlineData("schedule the budget review for Friday", "budget review", "Friday")]
    [InlineData("Schedule the monthly report task for Friday", "monthly report", "Friday")]
    [InlineData("please schedule Leaver audit for next Tuesday", "Leaver audit", "next Tuesday")]
    [InlineData("can you plan the security awareness project on Monday?", "security awareness", "Monday")]
    [InlineData("reschedule renewals review to the 14th", "renewals review", "the 14th")]
    [InlineData("slot in desk report tidy-up on Wednesday afternoon", "desk report tidy-up", "Wednesday")]
    [InlineData("schedule task: Estate report clean-up for 12/12", "Estate report clean-up", "12/12")]
    [InlineData("I need to schedule backup guardian testing for tomorrow", "backup guardian testing", "tomorrow")]
    [InlineData("schedule time to work on Sell Pack Target Creation on 9 December", "Sell Pack Target Creation", "9 December")]
    [InlineData("schedule budget review for finance on Friday", "budget review for finance", "Friday")]
    public void Scheduling_requests_keep_the_item_and_the_day_and_reach_no_other_command(string input, string target, string day)
    {
        var match = GuardianCommandParser.Parse(input);
        Assert.Equal(GuardianCommandIntent.ScheduleEntity, match.Intent);
        Assert.Equal(target, match.Argument);
        Assert.Equal(day, match.Detail);
    }

    [Fact]
    public void A_named_kind_and_time_of_day_are_kept()
    {
        var project = ScheduleRequestParser.Parse("schedule the security awareness project for Monday morning")!;
        Assert.Equal(GuardianEntityType.Project, project.Kind);
        Assert.Equal("morning", project.TimeOfDay);
        var task = ScheduleRequestParser.Parse("schedule task Payroll export on Friday at 2pm")!;
        Assert.Equal(GuardianEntityType.Task, task.Kind);
        Assert.Equal("Payroll export", task.Target);
        Assert.Equal("at 2pm", task.TimeOfDay);
    }

    [Theory]
    [InlineData("schedule a meeting with Craig for Friday")]
    [InlineData("schedule a new task to call Bob on Friday")]
    [InlineData("add a task to call Bob on Friday")]
    [InlineData("what's scheduled for Friday")]
    [InlineData("show my tasks for Friday")]
    [InlineData("schedule for Friday")]
    [InlineData("plan my day for tomorrow")]
    [InlineData("schedule time with Craig on Monday")]
    public void Creating_listing_and_meeting_requests_are_not_scheduling_of_an_existing_item(string input)
    {
        Assert.Null(ScheduleRequestParser.Parse(input));
        var match = GuardianCommandParser.Parse(input);
        Assert.False(match.Intent == GuardianCommandIntent.ScheduleEntity && match.Detail.Length > 0);
    }

    [Fact]
    public void Listing_a_day_is_not_scheduling()
    {
        Assert.NotEqual(GuardianCommandIntent.ScheduleEntity, GuardianCommandParser.Parse("schedule for Friday").Intent);
        Assert.NotEqual(GuardianCommandIntent.ScheduleEntity, GuardianCommandParser.Parse("what's scheduled for Friday?").Intent);
    }

    [Fact]
    public void Existing_commands_are_unchanged()
    {
        Assert.Equal(GuardianCommandIntent.PlanTomorrow, GuardianCommandParser.Parse("plan tomorrow").Intent);
        var undated = GuardianCommandParser.Parse("schedule Sell Pack Target Creation");
        Assert.Equal(GuardianCommandIntent.ScheduleEntity, undated.Intent);
        Assert.Equal("", undated.Detail);
    }

    [Theory]
    [InlineData("today", "2026-12-02")]
    [InlineData("tomorrow", "2026-12-03")]
    [InlineData("the day after tomorrow", "2026-12-04")]
    [InlineData("Friday", "2026-12-04")]
    [InlineData("this Friday", "2026-12-04")]
    [InlineData("next Friday", "2026-12-11")]
    [InlineData("Monday", "2026-12-07")]
    [InlineData("Wednesday", "2026-12-09")]
    [InlineData("this Wednesday", "2026-12-02")]
    [InlineData("the 14th", "2026-12-14")]
    [InlineData("the 1st", "2027-01-01")]
    [InlineData("9 December", "2026-12-09")]
    [InlineData("1 December", "2027-12-01")]
    [InlineData("December 9th", "2026-12-09")]
    [InlineData("12/12", "2026-12-12")]
    [InlineData("2026-12-10", "2026-12-10")]
    public void Day_phrases_resolve_to_the_requested_date(string phrase, string expected) =>
        Assert.Equal(DateOnly.ParseExact(expected, "yyyy-MM-dd"), ScheduleRequestParser.ResolveDay(phrase, Today));

    [Theory]
    [InlineData("next week")]
    [InlineData("sometime")]
    [InlineData("2026-12-01")]
    [InlineData("31/2")]
    public void Phrases_that_name_no_single_future_day_do_not_resolve(string phrase) =>
        Assert.Null(ScheduleRequestParser.ResolveDay(phrase, Today));

    private static readonly GuardianEntity Budget = new(GuardianEntityType.Task, "1", "Budget review");
    private static readonly GuardianEntity BudgetProject = new(GuardianEntityType.Project, "p1", "Budget review");
    private static readonly GuardianEntity Craig = new(GuardianEntityType.Person, "craig", "Craig");

    private static ScheduleDecision Decide(string input, params GuardianEntity[] entities)
    {
        var request = ScheduleRequestParser.Parse(input)!;
        var resolution = request.Target.Length == 0 ? null : GuardianEntityResolver.Resolve(request.Target, entities, request.Kind);
        return ScheduleRequestParser.Decide(request, Today, resolution);
    }

    [Fact]
    public void A_clear_request_schedules_the_item_on_the_requested_day()
    {
        var decision = Decide("schedule the budget review task for next Friday", Budget, Craig);
        Assert.True(decision.CanSchedule);
        Assert.Equal(Budget, decision.Entity);
        Assert.Equal(new DateOnly(2026, 12, 11), decision.Day);
    }

    [Theory]
    [InlineData("schedule it for Friday", "Which task or project")]
    [InlineData("schedule something for Friday", "Which task or project")]
    [InlineData("schedule the budget review task for next week", "Which day")]
    [InlineData("schedule the quarterly audit for Friday", "can't find")]
    [InlineData("schedule Craig for Friday", "can't find")]
    [InlineData("schedule budget review for Friday", "Which task or project did you mean")]
    public void Uncertain_requests_ask_instead_of_acting(string input, string question)
    {
        var decision = Decide(input, Budget, BudgetProject, Craig);
        Assert.False(decision.CanSchedule);
        Assert.Contains(question, decision.Question);
    }

    [Fact]
    public void A_named_kind_settles_a_tie_between_a_task_and_a_project()
    {
        var decision = Decide("schedule the budget review project for Friday", Budget, BudgetProject);
        Assert.True(decision.CanSchedule);
        Assert.Equal(BudgetProject, decision.Entity);
    }
}
