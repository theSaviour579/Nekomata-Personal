using Microsoft.Extensions.DependencyInjection;
using Nekomata.Core.Analytics;
using Nekomata.Core.Integrations;
using Nekomata.Core.Planning;
using Nekomata.Integrations.MicrosoftGraph.Calendar;
using Nekomata.Models.Planning;

namespace Nekomata.UI.ViewModels;

// "Plan my week": a recommended weekly plan from the existing ranking (after the actionability gate), placed around
// meetings, lunch and existing focus blocks with the reactive reserve kept free (WeeklyAllocationPlanner). It is offered
// as a normal Guardian proposal: nothing is booked until the user approves, the blocks go in together or not at all, and if
// the calendar or priorities changed in the meantime the plan is rebuilt and shown again instead of being applied.
public partial class MainViewModel
{
    private string? _weeklyPlanFingerprint;

    private async Task<(WeeklyPlan Plan, IReadOnlyList<WeeklyExclusion> Excluded)> BuildWeeklyPlanAsync()
    {
        var now = DateTimeOffset.Now;
        var days = WeeklyPlanning.WorkingWeek(now, _services.GetRequiredService<WorkingDaySettings>());
        IReadOnlyList<Nekomata.Integrations.MicrosoftGraph.Models.CalendarEvent> events = days.Count == 0 ? [] : await _services.GetRequiredService<ICalendarService>().GetEventsAsync(days[0].Start, days[^1].End);
        var (work, excluded) = WeeklyPlanning.WorkFrom(Workspace, days, Nekomata.Core.Guardian.FormalManner.UserFirstName);
        var options = new WeeklyPlanOptions
        {
            ReactivePercent = Prefs.ReactiveCapacityPercent,
            AvoidHours = _autopilotProfile.AvoidHours.ToHashSet(),
        };
        return (WeeklyAllocationPlanner.Plan(days, events, work, options, now), excluded);
    }

    private async Task PlanMyWeekAsync()
    {
        try
        {
            var (plan, excluded) = await BuildWeeklyPlanAsync();
            ShowWeeklyPlan(plan, excluded, prefix: "", suffix: "");
        }
        catch (Exception ex)
        {
            ShowPaletteResponse($"I couldn't build the weekly plan: {ex.GetBaseException().Message}. Nothing has been changed.");
        }
    }

    private void ShowWeeklyPlan(WeeklyPlan plan, IReadOnlyList<WeeklyExclusion> excluded, string prefix, string suffix = "")
    {
        var proposal = WeeklyPlanning.ToProposal(plan, excluded, Prefs.ReactiveCapacityPercent);
        ShowPaletteResponse(prefix + proposal.Message + suffix);
        if (proposal.Changes.Count == 0) return;
        _weeklyPlanFingerprint = plan.Fingerprint;
        PendingGuardianAction = proposal;
        PendingGuardianProject = null;
        GuardianProposalVisible = true;
        GuardianPanelExpanded = true;
    }

    /// <summary>Before a weekly plan is applied: rebuilt from the live calendar and current priorities. Returns false (and
    /// shows the new plan) when anything changed, so a stale plan is never booked.</summary>
    private async Task<bool> WeeklyPlanStillCurrentAsync()
    {
        var (plan, excluded) = await BuildWeeklyPlanAsync();
        if (plan.Fingerprint == _weeklyPlanFingerprint) return true;
        ShowWeeklyPlan(plan, excluded, "The calendar or priorities changed since I prepared that, so here is the plan again. Nothing was booked.\n\n");
        return false;
    }
}
