using Nekomata.Models.AI;
using Nekomata.Models.Business;
using Nekomata.Models.Projects;
using Nekomata.Models.Tasks;
using Nekomata.Models.Briefing;
namespace Nekomata.Models.Workspace;
using Nekomata.Models.Decision;
using Nekomata.Models.Missions;
using Nekomata.Models.Guardian;
using Nekomata.Models.Integrations;
using Nekomata.Models.Planning;
public class NekomataWorkspace
{
    public DateTime GeneratedAt { get; set; } = DateTime.Now;

    public List<NekomataTask> Tasks { get; set; } = [];

    /// <summary>Open tasks the actionability gate kept out of planning this time, each with why and the next step.</summary>
    public List<PlanningExclusion> PlanningExclusions { get; set; } = [];
    public List<NekomataProject> Projects { get; set; } = [];
    public List<BusinessMetric> BusinessMetrics { get; set; } = [];

    public FocusSummary Focus { get; set; } = new();
    public CapacitySummary Capacity { get; set; } = new();
    public AiRecommendation AiRecommendation { get; set; } = new();

    public WorkspaceState State { get; set; } = new();

    public MorningBriefing Briefing { get; set; } = new();

    public DecisionRecommendation Recommendation { get; set; } = new();

    public Mission CurrentMission { get; set; } = new();

    public GuardianState Guardian { get; set; } = new();

    public List<MissionCandidate> RankedMissionCandidates { get; set; } = [];

    public GuardianEvidence GuardianEvidence { get; set; }
    = new();
    public List<MissionCandidate> IntegrationMissionCandidates { get; set; }
    = [];
    public List<IntegrationStatus> Integrations { get; set; }
    = [];
    public List<MissionTimelineItem> Timeline { get; set; }
    = [];
    public List<GuardianInsight> Insights { get; set; }
    = [];
    public GuardianOutcomeSummary Outcomes { get; set; } = new();
    public List<GuardianPolicy> Policies { get; set; } = [];
    public List<GuardianWorkThread> WorkThreads { get; set; } = [];
    public List<GuardianUnboundContext> UnboundContext { get; set; } = [];
    public List<GuardianWorkThreadSummary> WorkThreadSummaries { get; set; } = [];
    public List<GuardianCalendarThreadContext> CalendarThreadContexts { get; set; } = [];
    public List<GuardianMissingWorkCandidate> MissingWorkCandidates { get; set; } = [];
    public List<ExpectedWorkCandidate> ExpectedWorkCandidates { get; set; } = [];
    public List<ProcessRequirement> ProcessRequirements { get; set; } = [];
    public List<GuardianNewCommitment> NewCommitments { get; set; } = [];
    public List<AnticipatedAction> AnticipatedActions { get; set; } = [];
    public List<DetectedOperationalIntent> DetectedOperationalIntents { get; set; } = [];
    public List<WorkThreadNextAction> WorkThreadNextActions { get; set; } = [];
    public List<ScheduledIntervention> ScheduledInterventions { get; set; } = [];
    public PredictionCalibrationSummary PredictionCalibration { get; set; } = new();
}

/// <summary>A task left out of planning: its state, why, and what would make it actionable.</summary>
public sealed record PlanningExclusion(long TaskId, string Title, string State, string Reason, string NextStep, bool FollowUpScheduled);
