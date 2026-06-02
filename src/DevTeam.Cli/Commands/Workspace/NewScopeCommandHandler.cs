using DevTeam.Core;

namespace DevTeam.Cli;

internal sealed class NewScopeCommandHandler(WorkspaceStore store, DevTeamRuntime runtime, IConsoleOutput output) : ICliCommandHandler
{
    private readonly WorkspaceStore _store = store;
    private readonly DevTeamRuntime _runtime = runtime;
    private readonly IConsoleOutput _output = output;

    public Task<int> ExecuteAsync(Dictionary<string, List<string>> options)
    {
        var state = _store.Load();

        var hasScope = state.Issues.Count > 0 || state.AgentRuns.Count > 0;
        if (!hasScope)
        {
            _output.WriteLine("No scope to archive — workspace is already clean.");
            return Task.FromResult(0);
        }

        var archivedScopeNumber = state.ScopeNumber;
        var archivesDir = Path.Combine(_store.WorkspacePath, "archives");
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        var outputPath = Path.Combine(archivesDir, $"scope-{archivedScopeNumber}-{timestamp}.zip");

        var archivePath = WorkspaceArchiveService.Export(_store.WorkspacePath, outputPath);

        _runtime.StartNewScope(state);
        _store.PurgeScope();
        _store.Save(state);

        _output.WriteLine($"Scope {archivedScopeNumber} archived to {archivePath}");
        _output.WriteLine($"Workspace reset to scope {state.ScopeNumber}. Use 'set-goal' to set a new goal.");
        WorkspaceStatusPrinter.PrintBudget(state.Budget);
        return Task.FromResult(0);
    }
}
