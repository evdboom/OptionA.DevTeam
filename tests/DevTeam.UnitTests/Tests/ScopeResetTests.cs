using DevTeam.Core;
using DevTeam.TestInfrastructure;

namespace DevTeam.UnitTests.Tests;

internal static class ScopeResetTests
{
    public static IEnumerable<TestCase> GetTests() =>
    [
        new("StartNewScope_ZerosScopeBudget", StartNewScope_ZerosScopeBudget),
        new("StartNewScope_AccumulatesLifetimeBudget", StartNewScope_AccumulatesLifetimeBudget),
        new("StartNewScope_BumpsScopeNumber", StartNewScope_BumpsScopeNumber),
        new("StartNewScope_ClearsIssuesAndRuns", StartNewScope_ClearsIssuesAndRuns),
        new("StartNewScope_ResetsPhaseToPlanningAndClearsGoal", StartNewScope_ResetsPhaseToPlanningAndClearsGoal),
        new("StartNewScope_ResetsIdSequences", StartNewScope_ResetsIdSequences),
        new("StartNewScope_PreservesBudgetCaps", StartNewScope_PreservesBudgetCaps),
        new("StartNewScope_PreservesRuntimeConfig", StartNewScope_PreservesRuntimeConfig),
        new("StartNewScope_TwiceAccumulatesCorrectLifetimeTotals", StartNewScope_TwiceAccumulatesCorrectLifetimeTotals),
        new("StartNewScope_WhenScopeIsClean_BumpsNumberAndKeepsLifetimeUnchanged", StartNewScope_WhenScopeIsClean_BumpsNumberAndKeepsLifetimeUnchanged),
    ];

    private static WorkspaceState BuildStateWithWork()
    {
        var state = new WorkspaceState
        {
            RepoRoot = "C:\\repo",
            Phase = WorkflowPhase.Execution,
            ActiveGoal = new GoalState { GoalText = "Build feature A" },
            ScopeNumber = 1,
            Budget = new BudgetState
            {
                TotalCreditCap = 50,
                PremiumCreditCap = 25,
                CreditsCommitted = 12.5,
                PremiumCreditsCommitted = 4.0,
                LifetimeCreditsCommitted = 0,
                LifetimePremiumCreditsCommitted = 0
            },
            NextIssueId = 5,
            NextRunId = 8,
            NextDecisionId = 3,
        };
        state.Issues.Add(new IssueItem { Id = 1, Title = "Issue 1", RoleSlug = "developer", Status = ItemStatus.Done });
        state.AgentRuns.Add(new AgentRun { Id = 1, IssueId = 1, RoleSlug = "developer" });
        state.Decisions.Add(new DecisionRecord { Id = 1, Title = "Some decision", Detail = "detail", Source = "plan" });
        state.Questions.Add(new QuestionItem { Id = 1, Text = "A question?", Status = QuestionStatus.Open });
        return state;
    }

    private static Task StartNewScope_ZerosScopeBudget()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();

        runtime.StartNewScope(state);

        Assert.That(state.Budget.CreditsCommitted == 0,
            $"Expected CreditsCommitted=0 after scope reset, got {state.Budget.CreditsCommitted}");
        Assert.That(state.Budget.PremiumCreditsCommitted == 0,
            $"Expected PremiumCreditsCommitted=0 after scope reset, got {state.Budget.PremiumCreditsCommitted}");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_AccumulatesLifetimeBudget()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();
        // Pre-existing lifetime (from a previous scope reset)
        state.Budget.LifetimeCreditsCommitted = 10.0;
        state.Budget.LifetimePremiumCreditsCommitted = 2.0;

        runtime.StartNewScope(state);

        Assert.That(state.Budget.LifetimeCreditsCommitted == 22.5,
            $"Expected LifetimeCreditsCommitted=22.5 (10+12.5), got {state.Budget.LifetimeCreditsCommitted}");
        Assert.That(state.Budget.LifetimePremiumCreditsCommitted == 6.0,
            $"Expected LifetimePremiumCreditsCommitted=6 (2+4), got {state.Budget.LifetimePremiumCreditsCommitted}");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_BumpsScopeNumber()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();
        state.ScopeNumber = 3;

        runtime.StartNewScope(state);

        Assert.That(state.ScopeNumber == 4,
            $"Expected ScopeNumber=4 after reset, got {state.ScopeNumber}");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_ClearsIssuesAndRuns()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();

        runtime.StartNewScope(state);

        Assert.That(state.Issues.Count == 0, "Issues should be cleared after scope reset");
        Assert.That(state.AgentRuns.Count == 0, "AgentRuns should be cleared after scope reset");
        Assert.That(state.Decisions.Count == 0, "Decisions should be cleared after scope reset");
        Assert.That(state.Questions.Count == 0, "Questions should be cleared after scope reset");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_ResetsPhaseToPlanningAndClearsGoal()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();

        runtime.StartNewScope(state);

        Assert.That(state.Phase == WorkflowPhase.Planning,
            $"Expected Phase=Planning after scope reset, got {state.Phase}");
        Assert.That(state.ActiveGoal is null, "ActiveGoal should be null after scope reset");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_ResetsIdSequences()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();

        runtime.StartNewScope(state);

        Assert.That(state.NextIssueId == 1, $"Expected NextIssueId=1, got {state.NextIssueId}");
        Assert.That(state.NextRunId == 1, $"Expected NextRunId=1, got {state.NextRunId}");
        Assert.That(state.NextDecisionId == 1, $"Expected NextDecisionId=1, got {state.NextDecisionId}");
        Assert.That(state.NextQuestionId == 1, $"Expected NextQuestionId=1, got {state.NextQuestionId}");
        Assert.That(state.NextPipelineId == 1, $"Expected NextPipelineId=1, got {state.NextPipelineId}");
        Assert.That(state.NextRoadmapId == 1, $"Expected NextRoadmapId=1, got {state.NextRoadmapId}");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_PreservesBudgetCaps()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();
        state.Budget.TotalCreditCap = 75;
        state.Budget.PremiumCreditCap = 30;

        runtime.StartNewScope(state);

        Assert.That(state.Budget.TotalCreditCap == 75,
            $"Expected TotalCreditCap=75 to survive scope reset, got {state.Budget.TotalCreditCap}");
        Assert.That(state.Budget.PremiumCreditCap == 30,
            $"Expected PremiumCreditCap=30 to survive scope reset, got {state.Budget.PremiumCreditCap}");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_PreservesRuntimeConfig()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork();
        state.Runtime.DefaultMaxIterations = 12;
        state.RepoRoot = "C:\\my-repo";

        runtime.StartNewScope(state);

        Assert.That(state.Runtime.DefaultMaxIterations == 12,
            "RuntimeConfiguration should survive scope reset");
        Assert.That(state.RepoRoot == "C:\\my-repo",
            "RepoRoot should survive scope reset");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_TwiceAccumulatesCorrectLifetimeTotals()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = BuildStateWithWork(); // 12.5 credits, 4.0 premium

        runtime.StartNewScope(state);

        // Second scope: spend 7 more credits
        state.Budget.CreditsCommitted = 7.0;
        state.Budget.PremiumCreditsCommitted = 1.5;
        state.Issues.Add(new IssueItem { Id = 1, Title = "New issue", RoleSlug = "developer" });

        runtime.StartNewScope(state);

        // Lifetime should now be 12.5 + 7.0 = 19.5 credits, 4.0 + 1.5 = 5.5 premium
        Assert.That(state.Budget.LifetimeCreditsCommitted == 19.5,
            $"Expected LifetimeCreditsCommitted=19.5, got {state.Budget.LifetimeCreditsCommitted}");
        Assert.That(state.Budget.LifetimePremiumCreditsCommitted == 5.5,
            $"Expected LifetimePremiumCreditsCommitted=5.5, got {state.Budget.LifetimePremiumCreditsCommitted}");
        Assert.That(state.ScopeNumber == 3, $"Expected ScopeNumber=3 after two resets, got {state.ScopeNumber}");
        return Task.CompletedTask;
    }

    private static Task StartNewScope_WhenScopeIsClean_BumpsNumberAndKeepsLifetimeUnchanged()
    {
        var runtime = new DevTeamRuntime(new FakeSystemClock());
        var state = new WorkspaceState
        {
            ScopeNumber = 2,
            Budget = new BudgetState
            {
                CreditsCommitted = 0,
                PremiumCreditsCommitted = 0,
                LifetimeCreditsCommitted = 10,
                LifetimePremiumCreditsCommitted = 3,
                TotalCreditCap = 50,
                PremiumCreditCap = 25
            }
        };

        runtime.StartNewScope(state);

        Assert.That(state.ScopeNumber == 3, $"Expected ScopeNumber=3, got {state.ScopeNumber}");
        Assert.That(state.Budget.LifetimeCreditsCommitted == 10,
            "Lifetime totals should not change when current scope spend was zero");
        return Task.CompletedTask;
    }
}
