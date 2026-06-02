using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using DevTeam.Cli;
using DevTeam.Core;
using Spectre.Console;

namespace DevTeam.Cli.Shell;

/// <summary>
/// Core service driving the interactive shell.
/// Replaces the old RunInteractiveShellAsync function from Program.cs.
/// Thread-safe: background loop threads may call Add* methods from any thread.
/// </summary>
internal sealed partial class ShellService(
    WorkspaceStore store,
    DevTeamRuntime runtime,
    LoopExecutor loopExecutor,
    ToolUpdateService toolUpdateService,
    ShellStartOptions startOptions,
    Action requestExit,
    ISystemClock? clock = null) : IDisposable
{
    private const string EnabledText = "enabled";
    private const string DisabledText = "disabled";
    private const string ProviderOption = "provider";
    private const string MaxIterationsOption = "max-iterations";
    private const string MaxSubagentsOption = "max-subagents";
    private const string GreenStyle = "green";
    private const int TokenPartialFlushChars = 72;
    private static readonly TimeSpan TokenPartialFlushInterval = TimeSpan.FromMilliseconds(300);

    // ── Dependencies ───────────────────────────────────────────────────────────

    private readonly WorkspaceStore _store = store;
    private readonly DevTeamRuntime _runtime = runtime;
    private readonly LoopExecutor _loopExecutor = loopExecutor;
    private readonly ToolUpdateService _toolUpdateService = toolUpdateService;
    private readonly ShellStartOptions _startOptions = startOptions;
    private readonly Action _requestExit = requestExit;
    private readonly ISystemClock _clock = clock ?? new SystemClock();
    private readonly ShellSessionDiagnostics _diagnostics = new();
    private readonly KeepAwakeController _keepAwake = new();

    // ── Mutable shell state ────────────────────────────────────────────────────

    private readonly object _gate = new();
    private readonly List<ShellMessage> _messages = [];
    private readonly List<(DateTimeOffset At, string Entry)> _history = [];
    private long _uiVersion;

    private Task<LoopExecutionReport>? _loopTask;
    private CancellationTokenSource? _loopCts;
    private string? _lastContextKey;
    private volatile string? _connectedStreamKey;
    private bool _keepAwakeEnabled;
    private string? _pendingScopeResetGoal;

    // ── Public surface ─────────────────────────────────────────────────────────

    public event Action? OnStateChanged;

    public IReadOnlyList<ShellMessage> Messages
    {
        get { lock (_gate) return [.. _messages]; }
    }

    public bool IsLoopRunning => _loopTask is { IsCompleted: false };

    public long UiVersion => Interlocked.Read(ref _uiVersion);

    public string PromptText => IsLoopRunning ? "devteam (running)> " : "devteam> ";

    /// <summary>Snapshot of data needed by the layout panels. Updated on every state change.</summary>
    public ShellLayoutSnapshot LayoutSnapshot
    {
        get { lock (_gate) return _layoutSnapshot; }
    }

    private ShellLayoutSnapshot _layoutSnapshot = ShellLayoutSnapshot.Empty;


    public IReadOnlyList<string> GetCommandHistory()
    {
        lock (_gate) return _history.Select(h => h.Entry).ToList();
    }


    // ── Initialization ─────────────────────────────────────────────────────────

    /// <summary>Called once from DevTeamShell.OnInitialized to set up the session.</summary>
    public async Task InitializeAsync()
    {
        TryLoadState(out var initialState);

        AddBanner(_store.WorkspacePath);

        // Background update check — fire and forget
        _ = NotifyAboutUpdateAsync();

        if (initialState is null)
        {
            AddLine("[dim]No workspace found.[/] Use [cyan]/start-here new[/] for a guided first run or [cyan]/init[/] [dim]--goal \"<your goal>\"[/] to get started.");
        }

        // Apply keep-awake
        _keepAwakeEnabled = GetNullableBoolOption(_startOptions.Options, "keep-awake")
            ?? initialState?.Runtime.KeepAwakeEnabled ?? false;
        if (_keepAwakeEnabled)
        {
            try
            {
                _keepAwake.SetEnabled(true);
                AddLine("[dim]Keep-awake enabled for this session.[/]");
            }
            catch (InvalidOperationException ex)
            {
                AddLine($"[dim]{Markup.Escape(ex.Message)}[/]");
            }
        }

        var adventureModeEnabled = GetNullableBoolOption(_startOptions.Options, "adventure") ?? false;
        SetAdventureMode(adventureModeEnabled);

        if (initialState is not null)
        {
            CheckAndUpdateContext(initialState);
            RefreshLayoutSnapshot(initialState);
            ShowSprintResumeHint(initialState);
        }

        await Task.CompletedTask; // keeps method async for future awaits
    }

    // ── Input processing ───────────────────────────────────────────────────────

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Interactive command router intentionally centralizes command handling.")]
    [SuppressMessage("Major Code Smell", "S1479", Justification = "Single switch keeps command routing explicit and discoverable.")]
    public async Task ProcessInputAsync(string line)
    {
        line = line.Trim();
        if (string.IsNullOrEmpty(line)) return;

        // ── Pending scope-reset confirmation ───────────────────────────────────
        if (_pendingScopeResetGoal is not null)
        {
            var answer = line.ToLowerInvariant();
            if (answer is "y" or "yes")
            {
                var pendingGoal = _pendingScopeResetGoal;
                _pendingScopeResetGoal = null;
                var current = _store.Load();
                var archivedScope = current.ScopeNumber;
                var archivesDir = Path.Combine(_store.WorkspacePath, "archives");
                var ts = _clock.UtcNow.ToString("yyyyMMdd-HHmmss");
                var exportedPath = WorkspaceArchiveService.Export(
                    _store.WorkspacePath,
                    Path.Combine(archivesDir, $"scope-{archivedScope}-{ts}.zip"));
                _runtime.StartNewScope(current);
                _store.PurgeScope();
                _runtime.SetGoal(current, pendingGoal);
                _store.Save(current);
                AddSuccess($"Scope {archivedScope} archived to [dim]{Markup.Escape(Path.GetFileName(exportedPath))}[/]. Workspace reset — goal updated.");
                RefreshContext(current);
            }
            else if (answer is "n" or "no" or "cancel" or "/cancel")
            {
                var pendingGoal = _pendingScopeResetGoal;
                _pendingScopeResetGoal = null;
                var current = _store.Load();
                _runtime.SetGoal(current, pendingGoal);
                _store.Save(current);
                AddSuccess("Goal updated (scope not reset).");
                RefreshContext(current);
            }
            else
            {
                AddHint("Type [cyan]y[/] to archive + reset, [cyan]n[/] to just update the goal, or [cyan]/cancel[/] to abort.");
            }
            return;
        }

        AddHistory(line);
        if (line.StartsWith("/", StringComparison.Ordinal))
        {
            AddLine($"[bold aqua]You:[/] [aqua]{Markup.Escape(line)}[/]");
        }

        TryLoadState(out var state);
        var openQuestions = state?.Questions.Where(q => q.Status == QuestionStatus.Open).ToList() ?? [];

        // ── @role prefix ────────────────────────────────────────────────────────
        if (line.StartsWith("@", StringComparison.Ordinal) && state is not null)
        {
            var spaceIdx = line.IndexOf(' ');
            var roleInput = spaceIdx > 1 ? line[1..spaceIdx] : line[1..];
            var userMsg = spaceIdx > 1 ? line[(spaceIdx + 1)..].Trim() : "";
            if (string.IsNullOrWhiteSpace(userMsg))
            {
                AddHint("Usage: [cyan]@role[/] <message>");
                return;
            }
            if (!_runtime.TryResolveRoleSlug(state, roleInput, out var roleSlug))
            {
                AddWarning($"Unknown role '{Markup.Escape(roleInput)}'. Known roles: {string.Join(", ", DevTeamRuntime.GetKnownRoleSlugs(state).OrderBy(s => s))}");
                return;
            }
            AddHint($"[italic]You → {Markup.Escape(roleSlug)}:[/] [dim]{Markup.Escape(userMsg.Length > 120 ? userMsg[..117] + "..." : userMsg)}[/]");
            await InvokeRoleDirectAsync(state, roleSlug, userMsg);
            RefreshContext(state);
            return;
        }

        // ── Non-slash smart handling ─────────────────────────────────────────────
        if (!line.StartsWith("/", StringComparison.Ordinal) && state is not null)
        {
            // Plain answer for first open question
            if (openQuestions.Count > 0 && !IsLoopRunning)
            {
                var q = openQuestions[0];
                _runtime.AnswerQuestion(state, q.Id, line);
                _store.Save(state);
                var stillOpen = state.Questions.Count(x => x.Status == QuestionStatus.Open);
                AddSuccess(stillOpen == 0 ? "Got it! All questions answered." : $"Got it! {stillOpen} question(s) remaining.");
                _lastContextKey = null;
                RefreshContext(_store.Load());
                return;
            }

            // "approve" / "yes" shortcut
            if (IsApproveIntent(line))
            {
                if (IsLoopRunning)
                {
                    AddWarning("A loop is running. Use /stop first, then approve.");
                    return;
                }
                var canApproveArch = state.Phase == WorkflowPhase.ArchitectPlanning && PlanWorkflow.IsAwaitingArchitectApproval(state);
                var canApprovePlan = state.Phase == WorkflowPhase.Planning && state.Issues.Any(i => i.IsPlanningIssue && i.Status == ItemStatus.Done);
                if (!canApproveArch && !canApprovePlan)
                {
                    AddHint("Nothing to approve right now. Use [dim]/plan[/] to generate a plan first.");
                    return;
                }
                if (canApproveArch)
                {
                    _runtime.ApproveArchitectPlan(state, "Approved via chat.");
                    _store.Save(state);
                    AddSuccess("Architect plan approved. Starting execution loop...");
                }
                else
                {
                    _runtime.ApprovePlan(state, "Approved via chat.");
                    _store.Save(state);
                    AddSuccess(state.Phase == WorkflowPhase.ArchitectPlanning
                        ? "Plan approved. Running architect planning..."
                        : "Plan approved. Starting execution loop...");
                }
                StartLoopInBackground(state, ParseOptions([]));
                _lastContextKey = null;
                return;
            }

            // Planning feedback
            if ((state.Phase == WorkflowPhase.Planning && state.Issues.Any(i => i.IsPlanningIssue && i.Status == ItemStatus.Done))
                || PlanWorkflow.IsAwaitingArchitectApproval(state))
            {
                if (IsLoopRunning)
                {
                    AddWarning("A loop is running. Use /stop first before sending planning feedback.");
                    return;
                }
                _runtime.RecordPlanningFeedback(state, line);
                _store.Save(state);
                AddEvent("✎", state.Phase == WorkflowPhase.ArchitectPlanning
                    ? "Captured architect plan feedback. Revising..."
                    : "Captured planning feedback. Revising...", "cyan");
                StartLoopInBackground(state, ParseOptions(["--max-iterations", "2"]));
                return;
            }
        }

        // ── Tokenize and dispatch ───────────────────────────────────────────────
        var tokens = TokenizeInput(line);
        if (tokens.Count == 0) return;

        var command = NormalizeCommand(tokens[0]);
        var options = ParseOptions(tokens.Skip(1).ToArray());

        try
        {
            if (!string.Equals(command, "bug", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(command, "bug-report", StringComparison.OrdinalIgnoreCase))
            {
                _diagnostics.RecordCommand(line);
            }

            switch (command)
            {
                case "exit":
                case "quit":
                    if (IsLoopRunning && _loopCts is not null)
                    {
                        await _loopCts.CancelAsync();
                    }
                    _requestExit();
                    return;

                case "help":
                    AddInteractiveHelp(GetBoolOption(options, "all", false));
                    break;

                case "adventure":
                {
                    var requested = GetPositionalValue(options) ?? GetOption(options, EnabledText);
                    if (string.IsNullOrWhiteSpace(requested))
                    {
                        AddHint($"Adventure mode is currently {(IsAdventureModeEnabled ? "[green]on[/]" : "[dim]off[/]" )}. Use [cyan]/adventure on[/] or [cyan]/adventure off[/].");
                        break;
                    }
                    var enable = ParseBoolOrThrow(requested, "Usage: /adventure [on|off]");
                    SetAdventureMode(enable);
                    AddSuccess(enable
                        ? "Adventure mode enabled. Arrow keys move, Enter chats, Esc returns to the normal shell."
                        : "Adventure mode disabled.");
                    break;
                }

                case "check-update":
                    await HandleCheckUpdateAsync();
                    break;

                case "update":
                    await HandleUpdateAsync();
                    break;

                case "customize":
                {
                    var target = Path.Combine(Environment.CurrentDirectory, ".devteam-source");
                    var force = GetBoolOption(options, "force", false);
                    CliWorkspaceHelper.CopyPackagedAssets(target, force);
                    CliWorkspaceHelper.ExportGitHubSkills(Environment.CurrentDirectory, force, AddSuccess);
                    break;
                }

                case "export":
                {
                    var archivePath = WorkspaceArchiveService.Export(_store.WorkspacePath, GetOption(options, "output"));
                    AddSuccess($"Exported workspace to {Markup.Escape(archivePath)}");
                    break;
                }

                case "import":
                {
                    var inputPath = GetOption(options, "input") ?? GetPositionalValue(options)
                        ?? throw new InvalidOperationException("Usage: /import --input PATH [--force]");
                    var importedPath = WorkspaceArchiveService.Import(inputPath, _store.WorkspacePath, GetBoolOption(options, "force", false));
                    AddSuccess($"Imported workspace into {Markup.Escape(importedPath)}");
                    break;
                }

                case "new-scope":
                {
                    var current = _store.Load();
                    var hasScope = current.Issues.Count > 0 || current.AgentRuns.Count > 0;
                    if (!hasScope)
                    {
                        AddLine("No scope to archive — workspace is already clean.");
                        break;
                    }
                    var archivedScope = current.ScopeNumber;
                    var archivesDir = Path.Combine(_store.WorkspacePath, "archives");
                    var ts = _clock.UtcNow.ToString("yyyyMMdd-HHmmss");
                    var exportedPath = WorkspaceArchiveService.Export(
                        _store.WorkspacePath,
                        Path.Combine(archivesDir, $"scope-{archivedScope}-{ts}.zip"));
                    _runtime.StartNewScope(current);
                    _store.PurgeScope();
                    _store.Save(current);
                    AddSuccess($"Scope {archivedScope} archived to [dim]{Markup.Escape(Path.GetFileName(exportedPath))}[/]. Workspace reset to scope {current.ScopeNumber}.");
                    AddHint("Use [cyan]/goal[/] to set a new goal.");
                    PrintBudget(current.Budget);
                    RefreshContext(current);
                    break;
                }

                case "start-here":
                {
                    TryLoadState(out var current);
                    var persona = GetPositionalValue(options);
                    AddSystem(OnboardingGuideBuilder.BuildMarkup(current, _runtime, persona), "start here");
                    break;
                }

                case "bug":
                case "bug-report":
                {
                    var redact = GetBoolOption(options, "redact-paths", true);
                    var histCount = GetIntOption(options, "history-count", 8);
                    var errCount = GetIntOption(options, "error-count", 5);
                    var report = BugReportBuilder.Build(_store, _runtime, _diagnostics, redact, histCount, errCount);
                    var savePath = GetOption(options, "save");
                    if (!string.IsNullOrWhiteSpace(savePath))
                    {
                        var fullPath = Path.GetFullPath(Path.IsPathRooted(savePath)
                            ? savePath
                            : Path.Combine(Environment.CurrentDirectory, savePath));
                        var dir = Path.GetDirectoryName(fullPath);
                        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                        await File.WriteAllTextAsync(fullPath, report);
                        AddSuccess($"Saved bug report to {Markup.Escape(fullPath)}");
                    }
                    AddSystem(Markup.Escape(report.TrimEnd()), "bug report");
                    break;
                }

                case "init":
                {
                    var force = GetBoolOption(options, "force", false);
                    if (!force && File.Exists(_store.StatePath))
                    {
                        AddLine($"Workspace already initialized at {Markup.Escape(_store.WorkspacePath)}. Use /init --force to reinitialize.");
                        break;
                    }
                    if (force && IsLoopRunning)
                    {
                        AddLine("A loop is running. Use [cyan]/stop[/] first before reinitializing the workspace.");
                        break;
                    }
                    var totalCap = GetDoubleOption(options, "total-credit-cap", 50);
                    var premiumCap = GetDoubleOption(options, "premium-credit-cap", 25);
                    var goal = GoalInputResolver.Resolve(
                        GetOption(options, "goal") ?? GetPositionalValue(options),
                        GetOption(options, "goal-file"),
                        Environment.CurrentDirectory);
                    var gitInit = GitWorkspace.EnsureRepository(Environment.CurrentDirectory);
                    var initialized = _store.Initialize(Environment.CurrentDirectory, totalCap, premiumCap);
                    var modeName = GetOption(options, "mode");
                    var providerName = GetOption(options, ProviderOption);
                    initialized.Runtime.KeepAwakeEnabled = GetBoolOption(options, "keep-awake", initialized.Runtime.KeepAwakeEnabled);
                    initialized.Runtime.WorkspaceMcpEnabled = GetBoolOption(options, "workspace-mcp", true);
                    initialized.Runtime.PipelineSchedulingEnabled = GetBoolOption(options, "pipeline-scheduling", true);
                    if (!string.IsNullOrWhiteSpace(modeName)) _runtime.SetMode(initialized, modeName);
                    if (!string.IsNullOrWhiteSpace(providerName)) ProviderSelectionService.SetDefaultProvider(initialized, providerName);
                    if (!string.IsNullOrWhiteSpace(goal)) _runtime.SetGoal(initialized, goal);
                    _store.Save(initialized);
                    CliWorkspaceHelper.ExportGitHubSkills(Environment.CurrentDirectory, force, AddSuccess);
                    AddSuccess($"Initialized workspace at {Markup.Escape(_store.WorkspacePath)}");
                    if (gitInit) AddSuccess($"Initialized git repository at {Markup.Escape(Path.GetFullPath(Environment.CurrentDirectory))}");
                    if (!string.IsNullOrWhiteSpace(goal)) AddSuccess($"Active goal saved: {Markup.Escape(goal)}");
                    AddHint($"Next step: run [cyan]/plan[/] to generate the high-level plan.");
                    break;
                }

                case "status":
                    PrintStatus(_store.Load());
                    break;

                case "roles":
                {
                    TryLoadState(out var current);
                    if (current is null)
                    {
                        AddWarning("No workspace loaded — run /init first.");
                        break;
                    }
                    var roles = current.Roles.OrderBy(r => r.Slug, StringComparer.OrdinalIgnoreCase).ToList();
                    if (roles.Count == 0)
                    {
                        AddHint("No roles loaded. Run [cyan]/customize[/] to copy the default prompt assets.");
                        break;
                    }
                    var sb = new StringBuilder();
                    sb.AppendLine("[bold]Available roles:[/]");
                    foreach (var role in roles)
                    {
                        var name = string.IsNullOrWhiteSpace(role.Name) ? role.Slug : role.Name;
                        sb.AppendLine($"  [cyan]@{Markup.Escape(role.Slug)}[/]  [dim]{Markup.Escape(name)}[/]");
                    }
                    sb.AppendLine();
                    sb.Append("[dim]Usage: @role <message>  e.g. @architect can you review our API design?[/]");
                    AddSystem(sb.ToString(), "roles");
                    break;
                }

                case "history":
                {
                    List<(DateTimeOffset At, string Entry)> snap;
                    lock (_gate) snap = [.. _history];
                    if (snap.Count == 0)
                    {
                        AddHint("No session history yet.");
                        break;
                    }
                    var sb = new StringBuilder();
                    var start = snap[0].At;
                    foreach (var (at, entry) in snap)
                    {
                        var elapsed = at - start;
                        sb.AppendLine($"[dim]+{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}[/] {Markup.Escape(entry)}");
                    }
                    AddSystem(sb.ToString().TrimEnd(), "history");
                    break;
                }

                case "add-issue":
                {
                    var current = _store.Load();

                    var request = new IssueRequest
                    {
                        Title = GetPositionalValue(options) ?? throw new InvalidOperationException("Missing issue title."),
                        Detail = GetOption(options, "detail") ?? "",
                        RoleSlug = GetOption(options, "role") ?? throw new InvalidOperationException($"Missing --role. Valid roles: {string.Join(", ", DevTeamRuntime.GetKnownRoleSlugs(current))}"),
                        Priority = GetIntOption(options, "priority", 50),
                        RoadmapItemId = GetNullableIntOption(options, "roadmap-item-id"),
                        DependsOn = GetMultiIntOption(options, "depends-on"),
                        Area = GetOption(options, "area"),

                    };

                    var issue = _runtime.AddIssue(current, request);
                    _store.Save(current);
                    AddSuccess($"Created issue #{issue.Id}: {Markup.Escape(issue.Title)} ({Markup.Escape(issue.RoleSlug)})");
                    break;
                }

                case "edit-issue":
                {
                    var current = _store.Load();
                    var request = IssueEditRequestParser.Parse(_runtime, current, options);
                    var issue = _runtime.EditIssue(current, request);
                    _store.Save(current);
                    AddSuccess($"Updated issue #{issue.Id}: {Markup.Escape(issue.Title)} ({Markup.Escape(issue.RoleSlug)}, priority {issue.Priority}, status {Markup.Escape(issue.Status.ToString().ToLowerInvariant())})");
                    break;
                }

                case "questions":
                    PrintQuestions(_store.Load());
                    break;

                case "plan":
                {
                    var current = _store.Load();
                    await ShowPlanAsync(current, options);
                    break;
                }

                case "diff-run":
                {
                    var current = _store.Load();
                    var values = GetPositionalValues(options);
                    if (values.Count is < 1 or > 2 || !int.TryParse(values[0], out var runId) || (values.Count == 2 && !int.TryParse(values[1], out _)))
                    {
                        throw new InvalidOperationException("Usage: /diff-run <run-id> [compare-run-id]");
                    }

                    var compareRunId = values.Count == 2 ? int.Parse(values[1]) : (int?)null;
                    var report = DevTeamRuntime.BuildRunDiff(current, runId, compareRunId);
                    AddSystem(RunDiffPrinter.BuildMarkup(report), "run diff");
                    break;
                }

                case "brownfield-log":
                {
                    var path = Path.Combine(_store.WorkspacePath, "brownfield-delta.md");
                    if (!File.Exists(path))
                    {
                        AddLine("No brownfield delta log yet.");
                        break;
                    }

                    AddSystem(Markup.Escape((await File.ReadAllTextAsync(path)).TrimEnd()), "brownfield log");
                    break;
                }

                case "sync":
                case "github-sync":
                {
                    var current = _store.Load();
                    var report = await new GitHubIssueSyncService().SyncAsync(current, _runtime, Environment.CurrentDirectory, CancellationToken.None);
                    _store.Save(current);
                    AddSuccess($"GitHub sync complete: {report.ImportedIssueCount} issue(s) imported, {report.UpdatedIssueCount} updated, {report.ImportedQuestionCount} question(s) imported, {report.UpdatedQuestionCount} updated, {report.SkippedCount} skipped.");
                    break;
                }

                case "goal":
                case "set-goal":
                {
                    var current = _store.Load();
                    var goal = GoalInputResolver.Resolve(
                        GetPositionalValue(options),
                        GetOption(options, "goal-file"),
                        Environment.CurrentDirectory)
                        ?? throw new InvalidOperationException("Missing goal text. Provide inline text or --goal-file PATH.");
                    var hasAccumulatedScope = current.Issues.Count > 0 || current.AgentRuns.Count > 0;
                    var isDifferentGoal = current.ActiveGoal is not null
                        && !string.Equals(current.ActiveGoal.GoalText, goal, StringComparison.Ordinal);
                    if (hasAccumulatedScope && isDifferentGoal)
                    {
                        _pendingScopeResetGoal = goal;
                        AddLine($"[bold]Scope change detected.[/] Workspace has {current.Issues.Count} issue(s) and {current.AgentRuns.Count} run(s) from scope {current.ScopeNumber}.");
                        AddHint("Archive current scope and reset? Type [cyan]y[/] to archive + reset, or [cyan]n[/] to just update the goal.");
                        break;
                    }
                    _runtime.SetGoal(current, goal);
                    _store.Save(current);
                    AddSuccess("Updated active goal.");
                    break;
                }

                case "pipeline":
                {
                    var current = _store.Load();
                    var source = current.Runtime.PipelineRolesCustomized ? "custom" : $"mode default ({current.Runtime.ActiveModeSlug})";
                    AddSystem($"[bold]Current pipeline[/]\n{Markup.Escape(string.Join(" -> ", current.Runtime.DefaultPipelineRoles))}\n[dim]{Markup.Escape(source)}[/]", "pipeline");
                    break;
                }

                case "set-pipeline":
                {
                    var current = _store.Load();
                    var values = GetPositionalValues(options);
                    if (values.Count == 0)
                    {
                        throw new InvalidOperationException("Usage: /set-pipeline <role...|default>");
                    }

                    if (values.Count == 1 && string.Equals(values[0], "default", StringComparison.OrdinalIgnoreCase))
                    {
                        _runtime.ResetDefaultPipelineRoles(current);
                        _store.Save(current);
                        AddSuccess($"Reset pipeline to mode default: {Markup.Escape(string.Join(" -> ", current.Runtime.DefaultPipelineRoles))}");
                        break;
                    }

                    _runtime.SetDefaultPipelineRoles(current, values);
                    _store.Save(current);
                    AddSuccess($"Updated pipeline: {Markup.Escape(string.Join(" -> ", current.Runtime.DefaultPipelineRoles))}");
                    break;
                }

                case "provider":
                {
                    var current = _store.Load();
                    var currentProvider = string.IsNullOrWhiteSpace(current.Runtime.DefaultProviderName) ? "(default Copilot auth)" : current.Runtime.DefaultProviderName;
                    var knownProviders = ProviderSelectionService.GetConfiguredProviderNames(current);
                    var body = new StringBuilder()
                        .AppendLine("[bold]Current provider[/]")
                        .AppendLine(Markup.Escape(currentProvider))
                        .AppendLine()
                        .AppendLine("[bold]Configured providers[/]")
                        .AppendLine(knownProviders.Count == 0
                            ? "[dim](none — add .devteam-source/PROVIDERS.json to enable BYOK providers)[/]"
                            : Markup.Escape(string.Join(", ", knownProviders)))
                        .ToString()
                        .TrimEnd();
                    AddSystem(body, "provider");
                    break;
                }

                case "set-provider":
                {
                    var current = _store.Load();
                    var providerArg = GetPositionalValue(options) ?? throw new InvalidOperationException("Usage: /set-provider <name|default>");
                    ProviderSelectionService.SetDefaultProvider(
                        current,
                        string.Equals(providerArg, "default", StringComparison.OrdinalIgnoreCase) ? null : providerArg);
                    _store.Save(current);
                    AddSuccess(string.IsNullOrWhiteSpace(current.Runtime.DefaultProviderName)
                        ? "Reset provider override to default Copilot auth."
                        : $"Updated default provider to {Markup.Escape(current.Runtime.DefaultProviderName)}.");
                    break;
                }

                case "mode":
                case "set-mode":
                {
                    var current = _store.Load();
                    var modeArg = GetPositionalValue(options) ?? throw new InvalidOperationException("Usage: /mode <slug>");
                    _runtime.SetMode(current, modeArg);
                    _store.Save(current);
                    AddSuccess($"Updated active mode to {Markup.Escape(current.Runtime.ActiveModeSlug)}.");
                    break;
                }

                case "keep-awake":
                case "set-keep-awake":
                {
                    TryLoadState(out var current);
                    var requested = GetPositionalValue(options) ?? GetOption(options, EnabledText);
                    if (string.IsNullOrWhiteSpace(requested))
                    {
                        var shellState = _keepAwakeEnabled ? EnabledText : DisabledText;
                        var workspaceSuffix = "";
                        if (current is not null)
                        {
                            var workspaceState = current.Runtime.KeepAwakeEnabled ? EnabledText : DisabledText;
                            workspaceSuffix = $" Workspace default: {workspaceState}.";
                        }

                        AddLine($"Keep-awake for this shell: {shellState}.{workspaceSuffix}");
                        break;
                    }
                    var enabled = ParseBoolOrThrow(requested, "Usage: /keep-awake <on|off>");
                    _keepAwakeEnabled = enabled;
                    try { _keepAwake.SetEnabled(enabled); } catch (InvalidOperationException ex) { AddWarning(ex.Message); }
                    if (current is not null)
                    {
                        _runtime.SetKeepAwake(current, enabled);
                        _store.Save(current);
                        AddSuccess($"Keep-awake {(enabled ? EnabledText : DisabledText)} for this shell and workspace.");
                    }
                    else
                    {
                        AddSuccess($"Keep-awake {(enabled ? EnabledText : DisabledText)} for this shell session.");
                    }
                    break;
                }

                case "approve":
                case "approve-plan":
                {
                    if (IsLoopRunning)
                    {
                        AddWarning("A loop is running. Use /stop first, then /approve.");
                        break;
                    }
                    var current = _store.Load();
                    var note = GetOption(options, "note") ?? GetPositionalValue(options) ?? "User approved the current plan.";
                    if (current.Phase == WorkflowPhase.ArchitectPlanning && PlanWorkflow.IsAwaitingArchitectApproval(current))
                    {
                        _runtime.ApproveArchitectPlan(current, note);
                        _store.Save(current);
                        AddSuccess("Architect plan approved. Starting execution loop...");
                        StartLoopInBackground(current, ParseOptions([]));
                    }
                    else
                    {
                        _runtime.ApprovePlan(current, note);
                        _store.Save(current);
                        AddSuccess(current.Phase == WorkflowPhase.ArchitectPlanning
                            ? "Plan approved. Running architect planning..."
                            : "Plan approved. Starting execution loop...");
                        StartLoopInBackground(current, ParseOptions([]));
                    }
                    AddHint("/stop to cancel · /wait to re-attach");
                    _lastContextKey = null;
                    break;
                }

                case "set-auto-approve":
                case "auto-approve":
                {
                    TryLoadState(out var current);
                    var requested = GetPositionalValue(options) ?? GetOption(options, "enabled");
                    if (string.IsNullOrWhiteSpace(requested))
                    {
                        AddLine($"Auto-approve: {(current?.Runtime.AutoApproveEnabled == true ? EnabledText : DisabledText)}.");
                        break;
                    }
                    var enabled = ParseBoolOrThrow(requested, "Usage: /auto-approve <on|off>");
                    if (current is not null)
                    {
                        _runtime.SetAutoApprove(current, enabled);
                        _store.Save(current);
                    }
                    AddSuccess($"Auto-approve {(enabled ? EnabledText : DisabledText)}.");
                    break;
                }

                case "set-max-iterations":
                case MaxIterationsOption:
                {
                    TryLoadState(out var current);
                    var requested = GetPositionalValue(options) ?? GetOption(options, "value");
                    if (string.IsNullOrWhiteSpace(requested))
                    {
                        AddLine($"Default max-iterations: {current?.Runtime.DefaultMaxIterations ?? 10}. Usage: /max-iterations <N>");
                        break;
                    }
                    if (!int.TryParse(requested, out var n) || n < 1)
                    {
                        AddError("max-iterations must be a positive integer.");
                        break;
                    }
                    if (current is not null)
                    {
                        _runtime.SetDefaultMaxIterations(current, n);
                        _store.Save(current);
                        AddSuccess($"Default max-iterations set to {n}.");
                    }
                    else AddWarning("No workspace loaded — run /init first.");
                    break;
                }

                case "set-max-subagents":
                case MaxSubagentsOption:
                {
                    TryLoadState(out var current);
                    var requested = GetPositionalValue(options) ?? GetOption(options, "value");
                    if (string.IsNullOrWhiteSpace(requested))
                    {
                        AddLine($"Default max-subagents: {current?.Runtime.DefaultMaxSubagents ?? 1}. Usage: /max-subagents <N>");
                        AddHint("1 = sequential (safe default) · 2–4 = parallel pipelines · higher = more concurrent agents");
                        break;
                    }
                    if (!int.TryParse(requested, out var n) || n < 1)
                    {
                        AddError("max-subagents must be a positive integer.");
                        break;
                    }
                    if (current is not null)
                    {
                        _runtime.SetDefaultMaxSubagents(current, n);
                        _store.Save(current);
                        AddSuccess($"Default max-subagents set to {n}.");
                        if (n > 4) AddHint("High subagent count can increase credit consumption quickly.");
                    }
                    else AddWarning("No workspace loaded — run /init first.");
                    break;
                }

                case "feedback":
                {
                    if (IsLoopRunning)
                    {
                        AddWarning("A loop is running. Use /stop first, then /feedback.");
                        break;
                    }
                    var current = _store.Load();
                    var feedbackText = GetPositionalValue(options) ?? throw new InvalidOperationException("Usage: /feedback <text>");
                    _runtime.RecordPlanningFeedback(current, feedbackText);
                    _store.Save(current);
                    AddEvent("✎", current.Phase == WorkflowPhase.ArchitectPlanning
                        ? "Captured architect plan feedback. Revising..."
                        : "Captured planning feedback. Revising...", "cyan");
                    var bgLogger2 = MakeBackgroundLogger(current);
                    var feedbackReport = await RunLoopCoreAsync(current, ParseOptions(["--max-iterations", "2"]), CancellationToken.None, bgLogger2);
                    AddEvent("✓", $"Revision complete ({feedbackReport.IterationsExecuted} iteration(s)). Final state: {Markup.Escape(feedbackReport.FinalState)}", GreenStyle);
                    AddHint(current.Phase == WorkflowPhase.ArchitectPlanning
                        ? "Type [bold]approve[/] to begin execution, or use [dim]/plan[/] to review."
                        : "Type [bold]approve[/] to proceed, or use [dim]/plan[/] to review.");
                    _lastContextKey = null;
                    RefreshContext(_store.Load());
                    break;
                }

                case "preview":
                {
                    var current = _store.Load();
                    if (PlanWorkflow.RequiresPlanningBeforeRun(current, _store))
                    {
                        AddLine("No plan has been written yet. Run [cyan]/plan[/] first.");
                        break;
                    }
                    if (PlanWorkflow.IsAwaitingApproval(current, _store))
                    {
                        AddLine("A plan is ready. Use [cyan]/plan[/] to review, type feedback to revise, or [cyan]/approve[/] to continue.");
                        break;
                    }

                    var usingSubagents = options.ContainsKey(MaxSubagentsOption) ? int.Parse(options[MaxSubagentsOption][0]) : current.Runtime.DefaultMaxSubagents;
                    AddSystem(RunPreviewPrinter.BuildPreviewMarkup(current, _runtime, usingSubagents), "preview");
                    AddHint("Use [cyan]/run[/] to start the loop, or [cyan]/max-subagents N[/] to change the previewed batch size.");
                    break;
                }

                case "answer":
                case "answer-question":
                {
                    var current = _store.Load();
                    var vals = GetPositionalValues(options);
                    if (vals.Count < 2) throw new InvalidOperationException("Usage: /answer <id> <answer>");
                    _runtime.AnswerQuestion(current, int.Parse(vals[0]), string.Join(" ", vals.Skip(1)));
                    _store.Save(current);
                    var remaining = current.Questions.Count(q => q.Status == QuestionStatus.Open);
                    AddSuccess(remaining == 0 ? "Got it! All questions answered." : $"Got it! {remaining} question(s) remaining.");
                    _lastContextKey = null;
                    RefreshContext(_store.Load());
                    break;
                }

                case "run":
                case "run-loop":
                {
                    if (IsLoopRunning)
                    {
                        AddLine("A loop is already running. Use [cyan]/stop[/] to cancel it or [cyan]/wait[/] to re-attach.");
                        break;
                    }
                    var current = _store.Load();
                    if (PlanWorkflow.RequiresPlanningBeforeRun(current, _store))
                    {
                        AddLine("No plan has been written yet. Run [cyan]/plan[/] first.");
                        break;
                    }
                    if (PlanWorkflow.IsAwaitingApproval(current, _store))
                    {
                        AddLine("A plan is ready. Use [cyan]/plan[/] to review, type feedback to revise, or [cyan]/approve[/] to continue.");
                        break;
                    }
                    var usingSubagents = options.ContainsKey(MaxSubagentsOption) ? int.Parse(options[MaxSubagentsOption][0]) : current.Runtime.DefaultMaxSubagents;
                    if (GetBoolOption(options, "dry-run", false))
                    {
                        AddSystem(RunPreviewPrinter.BuildPreviewMarkup(current, _runtime, usingSubagents), "preview");
                        AddHint("Dry run only — nothing was executed. Use [cyan]/run[/] to start the loop.");
                        break;
                    }
                    var usingIterations = options.ContainsKey(MaxIterationsOption) ? int.Parse(options[MaxIterationsOption][0]) : current.Runtime.DefaultMaxIterations;
                    AddHint($"max-iterations: [bold]{usingIterations}[/] · max-subagents: [bold]{usingSubagents}[/] [dim](change with /max-iterations N or /max-subagents N)[/]");
                    StartLoopInBackground(current, options);
                    AddEvent("🚀", "Loop started — running in the background. You can type commands while work progresses.", GreenStyle);
                    AddHint("/stop to cancel · /wait to re-attach · /status to check progress");
                    break;
                }

                case "connect":
                case "connect-to":
                {
                    if (!IsLoopRunning)
                    {
                        AddHint("No loop is running. Start one first with [cyan]/run[/].");
                        break;
                    }
                    var current = _store.Load();
                    var activeStreams = GetActiveStreams(current);
                    if (activeStreams.Count == 0)
                    {
                        AddHint("No agents are currently active.");
                        break;
                    }

                    var values = GetPositionalValues(options);
                    if (values.Count > 2)
                    {
                        AddHint("Usage: [cyan]/connect[/] [[slug [[issue-id]] | slug#issue-id | issue-id]]");
                        break;
                    }

                    var roleArg = values.Count > 0 ? values[0] : null;
                    var issueArg = values.Count > 1 ? values[1] : null;
                    var target = ResolveConnectedStreamTarget(activeStreams, roleArg, issueArg);

                    if (target is not ActiveStream selected)
                    {
                        if (string.IsNullOrWhiteSpace(roleArg) && activeStreams.Count == 1)
                        {
                            var only = activeStreams[0];
                            _connectedStreamKey = only.StreamKey;
                            AddEvent("📡", $"Connected to [cyan]{Markup.Escape(only.RoleSlug)}[/] issue [cyan]#{only.IssueId}[/] — streaming output will appear below.");
                            break;
                        }

                        if (string.IsNullOrWhiteSpace(roleArg))
                        {
                            AddHint($"Multiple agents running: {FormatStreamList(activeStreams)}. Specify one: [cyan]/connect <slug> <issue-id>[/]");
                            break;
                        }

                        if (!string.IsNullOrWhiteSpace(issueArg) && !int.TryParse(issueArg, out _))
                        {
                            AddHint("Issue id must be a number. Usage: [cyan]/connect <slug> <issue-id>[/]");
                            break;
                        }

                        if (TryParseStreamKey(roleArg!, out _, out _))
                        {
                            AddHint($"No active stream matches [cyan]{Markup.Escape(roleArg!)}[/]. Active streams: {FormatStreamList(activeStreams)}.");
                            break;
                        }

                        if (int.TryParse(roleArg, out var issueOnly))
                        {
                            AddHint($"No active stream for issue [cyan]#{issueOnly}[/]. Active streams: {FormatStreamList(activeStreams)}.");
                            break;
                        }

                        var sameRole = activeStreams
                            .Where(s => string.Equals(s.RoleSlug, roleArg, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (sameRole.Count > 1)
                        {
                            AddHint($"Multiple [cyan]{Markup.Escape(roleArg!)}[/] agents running: {FormatStreamList(sameRole)}. Specify one: [cyan]/connect {Markup.Escape(roleArg!)} <issue-id>[/]");
                            break;
                        }

                        AddHint($"No active stream matches [cyan]{Markup.Escape(roleArg!)}[/]. Active streams: {FormatStreamList(activeStreams)}.");
                        break;
                    }

                    _connectedStreamKey = selected.StreamKey;
                    AddEvent("📡", $"Connected to [cyan]{Markup.Escape(selected.RoleSlug)}[/] issue [cyan]#{selected.IssueId}[/] — streaming output will appear below.");
                    break;
                }

                case "disconnect":
                {
                    if (_connectedStreamKey is null)
                    {
                        AddHint("Not currently connected to any agent stream.");
                        break;
                    }
                    var was = _connectedStreamKey;
                    _connectedStreamKey = null;
                    AddEvent("📴", $"Disconnected from [cyan]{Markup.Escape(FormatStreamLabel(was))}[/].");
                    break;
                }

                case "stop":
                {
                    if (!IsLoopRunning)
                    {
                        AddHint("No loop is currently running.");
                        break;
                    }
                    if (_loopCts is not null)
                    {
                        await _loopCts.CancelAsync();
                    }
                    AddWarning("Stop requested — the loop will finish its current agent call then stop.");
                    break;
                }

                case "wait":
                {
                    if (_loopTask is null || _loopTask.IsCompleted)
                    {
                        AddHint("No loop is currently running.");
                        break;
                    }
                    AddEvent("⏳", "Waiting for loop to complete...", "dim");
                    try
                    {
                        var waitReport = await _loopTask;
                        var current = _store.Load();
                        AddSystem($"Loop finished — [bold]{waitReport.IterationsExecuted}[/] iteration(s). Final state: [cyan]{Markup.Escape(waitReport.FinalState)}[/]", "loop complete");
                        PrintBudget(current.Budget);
                        if (waitReport.FinalState == "awaiting-architect-approval") TryPrintArchitectSummary(current);
                        if (waitReport.FinalState == CoreConstants.LoopStates.ScopeComplete)
                        {
                            AddEvent("🎉", "[bold green]Scope complete[/] — all planned issues are done. Guardrail drift work may still be queued.", GreenStyle);
                            AddHint("Use [cyan]/export[/] to archive progress, or [cyan]/run[/] to continue with remaining drift/polish work.");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        AddWarning("Loop was cancelled.");
                    }
                    _loopTask = null;
                    _loopCts?.Dispose();
                    _loopCts = null;
                    _lastContextKey = null;
                    _connectedStreamKey = null;
                    RefreshContext(_store.Load());
                    break;
                }

                case "run-once":
                {
                    if (IsLoopRunning)
                    {
                        AddWarning("A loop is running. Use /stop first.");
                        break;
                    }
                    var current = _store.Load();
                    if (PlanWorkflow.RequiresPlanningBeforeRun(current, _store))
                    {
                        AddLine("No plan has been written yet. Run [cyan]/plan[/] first.");
                        break;
                    }
                    var result = _runtime.RunOnce(current, GetIntOption(options, MaxSubagentsOption, 3));
                    _store.Save(current);
                    PrintLoopResult(result);
                    PrintBudget(current.Budget);
                    break;
                }

                case "budget":
                {
                    var current = _store.Load();
                    var total = GetDoubleOption(options, "total", current.Budget.TotalCreditCap);
                    var premium = GetDoubleOption(options, "premium", current.Budget.PremiumCreditCap);
                    current.Budget.TotalCreditCap = total;
                    current.Budget.PremiumCreditCap = premium;
                    _store.Save(current);
                    PrintBudget(current.Budget);
                    break;
                }

                case "worktrees":
                {
                    if (!TryLoadState(out var current) || current is null)
                    {
                        AddWarning("No workspace found. Use [cyan]/init[/] to create one first.");
                        break;
                    }
                    if (tokens.Count > 1)
                    {
                        var flag = tokens[1].Trim().ToLowerInvariant();
                        if (flag is "on" or "true" or "1")
                        {
                            current.Runtime.WorktreeMode = true;
                            _store.Save(current);
                            AddSuccess("Worktree mode enabled. Each parallel agent run will execute in its own git worktree branch.");
                        }
                        else if (flag is "off" or "false" or "0")
                        {
                            current.Runtime.WorktreeMode = false;
                            _store.Save(current);
                            AddSuccess("Worktree mode disabled.");
                        }
                        else
                        {
                            AddWarning($"Unknown value '{Markup.Escape(tokens[1])}'. Use /worktrees on or /worktrees off.");
                        }
                        break;
                    }

                    // Display current state and active worktrees
                    var modeLabel = current.Runtime.WorktreeMode ? "[green]enabled[/]" : "[dim]disabled[/]";
                    AddLine($"Worktree mode: {modeLabel}");
                    if (current.Worktrees.Count == 0)
                    {
                        AddLine("[dim]No active worktrees.[/]");
                    }
                    else
                    {
                        foreach (var wt in current.Worktrees)
                        {
                            var statusColor = wt.Status switch
                            {
                                WorktreeStatus.Active => "cyan",
                                WorktreeStatus.Merged => "green",
                                WorktreeStatus.Conflicted => "red",
                                _ => "white"
                            };
                            AddLine($"  [bold]#{wt.IssueId}[/] run #{wt.RunId} [{statusColor}]{wt.Status}[/]  {Markup.Escape(wt.BranchName)}  [dim]{Markup.Escape(wt.WorktreePath)}[/]");
                        }
                    }
                    break;
                }

                case "recon":
                {
                    TryLoadState(out var current);
                    if (current is null)
                    {
                        AddWarning("No workspace loaded — run /init first.");
                        break;
                    }
                    if (IsLoopRunning)
                    {
                        AddWarning("A loop is running. Use /stop first before running recon.");
                        break;
                    }
                    var backend = GetOption(options, "backend") ?? "sdk";
                    var timeout = TimeSpan.FromSeconds(GetIntOption(options, "timeout-seconds", 120));
                    AddLine("Running codebase reconnaissance... (this may take a moment)");
                    var reconTask = Task.Run(async () =>
                    {
                        try
                        {
                            var recon = new ReconService(new DefaultAgentClientFactory());
                            var context = await recon.RunAsync(current, _store, backend, timeout, CancellationToken.None);
                            if (!string.IsNullOrWhiteSpace(context))
                            {
                                AddSuccess("Project map / codebase context updated and saved to .devteam/codebase-context.md");
                            }
                            else
                            {
                                AddWarning("Recon completed but returned empty context.");
                            }
                        }
                        catch (Exception ex)
                        {
                            AddError($"Recon failed: {ex.Message}");
                        }
                        NotifyStateChanged();
                    });
                    _ = reconTask;
                    break;
                }

                default:
                {
                    _diagnostics.RecordError($"Unknown command: {tokens[0]}");
                    AddLine($"Unknown command '[yellow]{Markup.Escape(tokens[0])}[/]'. Type [cyan]/help[/].");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _diagnostics.RecordError(ex.Message);
            AddError(ex.Message);
        }

        // Check for state context changes after command completes
        TryLoadState(out var freshState);
        if (freshState is not null) RefreshContext(freshState);
    }

    // ── Loop management ────────────────────────────────────────────────────────

    private void StartLoopInBackground(WorkspaceState state, Dictionary<string, List<string>> options)
    {
        ResetCycleState();
        var cts = new CancellationTokenSource();
        _loopCts = cts;
        var bgLogger = MakeBackgroundLogger(state);
        _loopTask = RunLoopCoreAsync(state, options, cts.Token, bgLogger);
        _loopTask.ContinueWith(t =>
        {
            try
            {
                if (t.IsCanceled || (t.IsFaulted && t.Exception?.GetBaseException() is OperationCanceledException))
                {
                    AddWarning("Loop was cancelled.");
                }
                else if (t.IsFaulted)
                {
                    AddError($"Loop failed: {Markup.Escape(t.Exception?.GetBaseException().Message ?? "unknown error")}");
                }
                else
                {
                    var r = t.Result;
                    var completedState = _store.Load();
                    AddSystem($"Loop finished — [bold]{r.IterationsExecuted}[/] iteration(s). Final state: [cyan]{Markup.Escape(r.FinalState)}[/]", "loop complete");
                    AddHistory($"loop complete — {r.IterationsExecuted} iteration(s), state: {r.FinalState}");
                    PrintBudget(completedState.Budget);
                    if (r.FinalState == "awaiting-architect-approval") TryPrintArchitectSummary(completedState);
                    if (r.FinalState == CoreConstants.LoopStates.ScopeComplete)
                    {
                        AddEvent("🎉", "[bold green]Scope complete[/] — all planned issues are done. Guardrail drift work may still be queued.", GreenStyle);
                        AddHint("Use [cyan]/export[/] to archive progress, or [cyan]/run[/] to continue with remaining drift/polish work.");
                    }
                }
            }
            catch { /* swallow continuation errors */ }

            _loopTask = null;
            _loopCts?.Dispose();
            _loopCts = null;
            _lastContextKey = null;
            _connectedStreamKey = null;

            TryLoadState(out var finalState);
            if (finalState is not null) RefreshContext(finalState);
        }, TaskScheduler.Default);
    }

    private async Task<LoopExecutionReport> RunLoopCoreAsync(
        WorkspaceState state,
        Dictionary<string, List<string>> options,
        CancellationToken cancellationToken,
        Action<string>? logger = null)
    {
        var backend = GetOption(options, "backend") ?? "sdk";
        var providerName = GetOption(options, ProviderOption);
        var maxSubagents = GetIntOption(options, MaxSubagentsOption, state.Runtime.DefaultMaxSubagents);
        var maxIterations = GetIntOption(options, MaxIterationsOption, state.Runtime.DefaultMaxIterations);
        var timeoutSeconds = GetIntOption(options, "timeout-seconds", 600);
        var planningTimeoutSeconds = GetIntOption(options, "planning-timeout-seconds", 1200);
        var verbosity = ParseVerbosity(GetOption(options, "verbosity"));
        if (!string.IsNullOrWhiteSpace(providerName))
        {
            ProviderSelectionService.GetRequiredProvider(state, providerName);
        }

        Action<string> log = logger ?? MakeBackgroundLogger();

        var executionOptions = new LoopExecutionOptions
        {
            Backend = backend,
            ProviderName = providerName,
            MaxSubagents = maxSubagents,
            MaxIterations = maxIterations,
            AgentTimeout = TimeSpan.FromSeconds(timeoutSeconds),
            PlanningAgentTimeout = TimeSpan.FromSeconds(planningTimeoutSeconds),
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            Verbosity = verbosity,
            ProgressReporter = ReportLoopProgress,
            TokenReporter = MakeTokenReporter()
        };

        var report = await _loopExecutor.RunAsync(state, executionOptions, log, cancellationToken);
        _store.Save(state);
        return report;
    }

    private Action<string> MakeBackgroundLogger(WorkspaceState? stateForLayout = null) =>
        msg =>
        {
            AddLoopLog(msg);
            if (stateForLayout is not null) RefreshLayoutSnapshot(stateForLayout);
        };

    /// <summary>
    /// Returns a token reporter that buffers streaming tokens per active stream key
    /// and flushes completed lines (plus partial chunks) to the progress panel.
    /// Use [cyan]/connect[/] or [cyan]/connect-to[/] to attach and [cyan]/disconnect[/] to detach.
    /// </summary>
    private Action<string, string> MakeTokenReporter()
    {
        var lineBuffers = new ConcurrentDictionary<string, StreamTokenBuffer>(StringComparer.OrdinalIgnoreCase);
        return (streamKey, token) =>
        {
            if (!string.Equals(_connectedStreamKey, streamKey, StringComparison.OrdinalIgnoreCase))
                return;

            var streamLabel = FormatStreamLabel(streamKey);
            var buf = lineBuffers.GetOrAdd(streamKey, _ => new StreamTokenBuffer());
            lock (buf.Gate)
            {
                buf.Buffer.Append(token);
                var text = buf.Buffer.ToString();
                var lastNl = text.LastIndexOf('\n');

                if (lastNl >= 0)
                {
                    var lines = text[..lastNl].Split('\n');
                    buf.Buffer.Clear();
                    buf.Buffer.Append(text[(lastNl + 1)..]);

                    foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
                        AddLoopLog($"  [{streamLabel}] {line.TrimEnd()}\r");

                    buf.LastFlushAt = _clock.UtcNow;
                }

                var now = _clock.UtcNow;
                if (buf.Buffer.Length == 0) return;

                var elapsed = now - buf.LastFlushAt;
                if (buf.Buffer.Length < TokenPartialFlushChars && elapsed < TokenPartialFlushInterval)
                    return;

                var fragment = buf.Buffer.ToString().Trim();
                if (fragment.Length > 0)
                    AddLoopLog($"  [{streamLabel}] {fragment}");

                buf.Buffer.Clear();
                buf.LastFlushAt = now;
            }
        };
    }

    private readonly record struct ActiveStream(string StreamKey, string RoleSlug, int IssueId);

    private sealed class StreamTokenBuffer
    {
        public object Gate { get; } = new();
        public StringBuilder Buffer { get; } = new();
        public DateTimeOffset LastFlushAt { get; set; } = DateTimeOffset.MinValue;
    }

    private static List<ActiveStream> GetActiveStreams(WorkspaceState state) =>
        state.AgentRuns
            .Where(r => r.Status == AgentRunStatus.Running)
            .Select(r => new ActiveStream(BuildStreamKey(r.RoleSlug, r.IssueId), r.RoleSlug, r.IssueId))
            .OrderBy(r => r.RoleSlug, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.IssueId)
            .ToList();

    private static ActiveStream? FindActiveStream(IReadOnlyList<ActiveStream> activeStreams, Func<ActiveStream, bool> predicate)
    {
        foreach (var activeStream in activeStreams)
        {
            if (predicate(activeStream))
                return activeStream;
        }

        return null;
    }

    private static ActiveStream? ResolveConnectedStreamTarget(IReadOnlyList<ActiveStream> activeStreams, string? roleArg, string? issueArg)
    {
        if (string.IsNullOrWhiteSpace(roleArg))
            return activeStreams.Count == 1 ? activeStreams[0] : null;

        if (!string.IsNullOrWhiteSpace(issueArg) && int.TryParse(issueArg, out var issueFromSecondArg))
            return FindActiveStream(activeStreams, s =>
                s.IssueId == issueFromSecondArg &&
                string.Equals(s.RoleSlug, roleArg, StringComparison.OrdinalIgnoreCase));

        if (TryParseStreamKey(roleArg, out var roleFromKey, out var issueFromKey))
            return FindActiveStream(activeStreams, s =>
                s.IssueId == issueFromKey &&
                string.Equals(s.RoleSlug, roleFromKey, StringComparison.OrdinalIgnoreCase));

        if (int.TryParse(roleArg, out var issueOnly))
            return FindActiveStream(activeStreams, s => s.IssueId == issueOnly);

        var sameRole = activeStreams
            .Where(s => string.Equals(s.RoleSlug, roleArg, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return sameRole.Count == 1 ? sameRole[0] : null;
    }

    private static string FormatStreamList(IEnumerable<ActiveStream> streams) =>
        string.Join(", ", streams.Select(s => $"[cyan]{Markup.Escape(BuildStreamKey(s.RoleSlug, s.IssueId))}[/]"));

    private static string BuildStreamKey(string roleSlug, int issueId) => $"{roleSlug}#{issueId}";

    private static string FormatStreamLabel(string streamKey)
    {
        if (!TryParseStreamKey(streamKey, out var roleSlug, out var issueId))
            return streamKey;

        return $"{roleSlug} issue #{issueId}";
    }

    private static bool TryParseStreamKey(string value, out string roleSlug, out int issueId)
    {
        roleSlug = string.Empty;
        issueId = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var idx = value.LastIndexOf('#');
        if (idx <= 0 || idx == value.Length - 1) return false;

        var role = value[..idx].Trim();
        var issuePart = value[(idx + 1)..].Trim();
        if (role.Length == 0 || !int.TryParse(issuePart, out var parsedIssue)) return false;

        roleSlug = role;
        issueId = parsedIssue;
        return true;
    }

    // ── Plan workflow ──────────────────────────────────────────────────────────

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Flow intentionally mirrors user-facing planning states.")]
    private async Task ShowPlanAsync(WorkspaceState state, Dictionary<string, List<string>> options)
    {
        var planningOptions = options.ToDictionary(p => p.Key, p => p.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        if (!planningOptions.ContainsKey(MaxIterationsOption)) planningOptions[MaxIterationsOption] = ["1"];
        if (!planningOptions.ContainsKey(MaxSubagentsOption)) planningOptions[MaxSubagentsOption] = ["1"];

        var result = await PlanWorkflow.EnsurePlanAsync(
            _store,
            state,
            planningState =>
            {
                AddLine("No plan has been written yet. Running the planner...");
                var freshState = _store.Load();
                return RunLoopCoreAsync(freshState, planningOptions, CancellationToken.None, MakeBackgroundLogger(freshState));
            });

        switch (result.Status)
        {
            case PlanPreparationStatus.MissingGoal:
                AddLine($"No active goal is set yet. Use [cyan]/goal[/] or [cyan]/init[/] --goal first.");
                return;
            case PlanPreparationStatus.Failed:
                AddLine("The planner ran, but no plan file was written yet.");
                if (result.Report?.FinalState == "waiting-for-user")
                    AddLine($"Answer the open questions first with [cyan]/answer[/].");
                return;
            case PlanPreparationStatus.Generated:
                AddSuccess("Plan generated.");
                break;
        }

        // Reload state since the plan loop may have changed it
        state = _store.Load();

        if (state.Phase == WorkflowPhase.ArchitectPlanning)
        {
            if (TryPrintArchitectSummary(state)) return;
            AddLine($"High-level plan approved. Phase: [cyan]ArchitectPlanning[/]");
            AddLine($"Run [cyan]/run[/] to let the architect create execution issues, then [cyan]/approve[/] again.");
            return;
        }

        // Show plan file
        var planPath = Path.Combine(_store.WorkspacePath, "plan.md");
        if (File.Exists(planPath))
            AddSystem(Markup.Escape((await File.ReadAllTextAsync(planPath)).TrimEnd()), "plan");
        else
            AddHint("No plan has been written yet.");

        // Show open questions
        var questionReport = _runtime.BuildStatusReport(state);
        var openQs = questionReport.OpenQuestions.OrderBy(q => q.Id).ToList();
        if (openQs.Count > 0)
        {
            var sb = new StringBuilder($"[bold]─── {openQs.Count} open question{(openQs.Count == 1 ? "" : "s")} ───[/]\n");
            if (questionReport.IsWaitingOnBlockingQuestion && questionReport.OldestBlockingQuestionAge is { } stallAge)
            {
                sb.AppendLine($"[yellow]Stalled on user input[/] [dim](oldest blocking question asked {Markup.Escape(WorkspaceStatusPrinter.FormatQuestionAge(stallAge))})[/]");
            }
            foreach (var oq in openQs)
            {
                sb.AppendLine($"  {WorkspaceStatusPrinter.BuildQuestionLineMarkup(oq, questionReport.OpenQuestionAges)}");
            }
            sb.Append($"Answer with: [cyan]/answer[/] <id> <text>");
            AddSystem(sb.ToString(), "questions");
        }

        if (state.Phase == WorkflowPhase.Planning)
        {
            AddLine($"Reply with feedback as plain text or use [cyan]/approve[/] when the plan looks good.");
            return;
        }

        if (PlanWorkflow.IsAwaitingArchitectApproval(state))
            AddLine($"Reply with feedback as plain text or use [cyan]/approve[/] when the architect plan looks good.");
    }

    // ── Role invocation ────────────────────────────────────────────────────────

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Budget and fallback checks are intentionally explicit for operator clarity.")]
    private async Task InvokeRoleDirectAsync(WorkspaceState state, string roleSlug, string userMessage)
    {
        var policy = DevTeamRuntime.GetRoleModelPolicy(state, roleSlug);
        var model = policy.PrimaryModel;
        var cost = state.Models.FirstOrDefault(m => string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase))?.Cost ?? 1;
        var remaining = state.Budget.TotalCreditCap - state.Budget.CreditsCommitted;
        if (remaining < cost && cost > 0)
        {
            var fallback = policy.FallbackModel;
            var fallbackCost = state.Models.FirstOrDefault(m => string.Equals(m.Name, fallback, StringComparison.OrdinalIgnoreCase))?.Cost ?? 0;
            if (remaining >= fallbackCost)
            {
                AddWarning($"Budget low — falling back to {Markup.Escape(fallback)}");
                model = fallback;
                cost = fallbackCost;
            }
            else
            {
                var freeModel = state.Models.FirstOrDefault(m => Math.Abs(m.Cost) < double.Epsilon && m.IsDefault)
                    ?? state.Models.FirstOrDefault(m => Math.Abs(m.Cost) < double.Epsilon);
                if (freeModel is not null)
                {
                    AddWarning($"Budget exhausted — falling back to free model {Markup.Escape(freeModel.Name)}");
                    model = freeModel.Name;
                    cost = 0;
                }
                else
                {
                    AddWarning("Budget exhausted and no free model available. Use /budget to increase.");
                    return;
                }
            }
        }

        var prompt = AgentPromptBuilder.BuildAdHocPrompt(state, roleSlug, userMessage);
        var sessionId = $"devteam-adhoc-{roleSlug}";
        var provider = ProviderSelectionService.ResolveProvider(state, model);
        AddEvent("→", $"Asking {Markup.Escape(roleSlug)} via {Markup.Escape(model)}...", "dim cyan");

        var client = new DefaultAgentClientFactory().Create("sdk");
        try
        {
            var response = await client.InvokeAsync(new AgentInvocationRequest
            {
                Prompt = prompt,
                Model = model,
                SessionId = sessionId,
                WorkingDirectory = state.RepoRoot,
                WorkspacePath = _store.WorkspacePath,
                Provider = provider,
                Timeout = TimeSpan.FromMinutes(10),
                EnableWorkspaceMcp = state.Runtime.WorkspaceMcpEnabled,
                WorkspaceMcpServerName = state.Runtime.WorkspaceMcpServerName,
                ExternalMcpServers = state.McpServers
            });

            state.Budget.CreditsCommitted += cost;
            if (policy.AllowPremium) state.Budget.PremiumCreditsCommitted += cost;

            var parsed = AgentPromptBuilder.ParseResponse(response);
            AddAgent(roleSlug, string.IsNullOrWhiteSpace(parsed.Summary) ? "(no summary)" : parsed.Summary);

            if (parsed.Issues.Count > 0)
            {
                var anchor = state.Issues.FirstOrDefault(i => !i.IsPlanningIssue) ?? state.Issues.FirstOrDefault();
                if (anchor is not null)
                {
                    _runtime.AddGeneratedIssues(state, anchor.Id, parsed.Issues);
                    AddSuccess($"{parsed.Issues.Count} issue(s) proposed and added to the board.");
                }
            }
            if (parsed.Questions.Count > 0)
            {
                _runtime.AddQuestions(state, parsed.Questions);
                AddWarning($"{parsed.Questions.Count} question(s) added — they'll appear at the prompt.");
            }

            DevTeamRuntime.MergeWorkspaceAdditions(state, _store.Load());
            _store.Save(state);
        }
        catch (Exception ex)
        {
            AddError($"Agent error: {Markup.Escape(ex.Message)}");
        }
    }

    // ── Context tracking ───────────────────────────────────────────────────────

    private void CheckAndUpdateContext(WorkspaceState state)
    {
        var openQuestions = state.Questions.Where(q => q.Status == QuestionStatus.Open).ToList();
        var readyIssueCount = state.Phase == WorkflowPhase.Execution
            ? _runtime.GetReadyIssuesPreview(state, Math.Max(1, state.Runtime.DefaultMaxSubagents)).Count
            : 0;
        var planAwaiting = !IsLoopRunning
            && state.Phase == WorkflowPhase.Planning
            && state.Issues.Any(i => i.IsPlanningIssue && i.Status == ItemStatus.Done)
            && openQuestions.Count == 0;
        var archAwaiting = !IsLoopRunning
            && PlanWorkflow.IsAwaitingArchitectApproval(state)
            && openQuestions.Count == 0;

        var contextKey = $"{state.Phase}|q:{string.Join(",", openQuestions.Select(q => q.Id))}|pa:{planAwaiting}|arch:{archAwaiting}|loop:{IsLoopRunning}|ready:{readyIssueCount}";

        if (contextKey == _lastContextKey) return;
        _lastContextKey = contextKey;

        if (openQuestions.Count > 0 && !IsLoopRunning)
        {
            var q = openQuestions[0];
            AddQuestion(q.Text, q.IsBlocking, 1, openQuestions.Count);
            AddHint(openQuestions.Count > 1
                ? $"Type your answer (question 1 of {openQuestions.Count}), or [dim]/questions[/] to see all."
                : "Type your answer below.");
        }
        else if (openQuestions.Count > 0)
        {
            AddWarning($"{openQuestions.Count} open question(s) — the loop may be paused. Use /answer <id> <text>.");
        }
        else
        {
            var workflowGuide = BuildWorkflowGuideMarkup(state, IsLoopRunning, readyIssueCount);
            if (!string.IsNullOrWhiteSpace(workflowGuide))
            {
                AddSystem(workflowGuide, "workflow guide");
            }
        }
    }

    private void RefreshContext(WorkspaceState state)
    {
        CheckAndUpdateContext(state);
        RefreshLayoutSnapshot(state);
    }

    private void RefreshLayoutSnapshot(WorkspaceState state)
    {
        // Only show Running agent slots when the loop is actually alive.
        // Runs left in Running state from a previously killed session are stale and should
        // not appear in the Agents panel or trigger showMiddle.
        var loopAlive = IsLoopRunning;
        var agents = state.AgentRuns
            .Where(r => r.Status == AgentRunStatus.Queued
                     || (r.Status == AgentRunStatus.Running && loopAlive))
            .Select(r =>
            {
                var issue = state.Issues.FirstOrDefault(i => i.Id == r.IssueId);
                return new AgentSlot(r.Id, r.IssueId, r.RoleSlug, issue?.Title ?? $"Issue #{r.IssueId}", r.Status);
            })
            .ToList();

        var phase = state.Phase;
        var cycle = GetCycleSnapshot();

        lock (_gate)
        {
            _layoutSnapshot = new ShellLayoutSnapshot(phase, agents)
            {
                CurrentCycle = cycle
            };
        }

        var roadmap = state.Issues
            .Where(i => !i.IsPlanningIssue)
            .OrderByDescending(i => i.Priority).ThenBy(i => i.Id)
            .Select(i => new RoadmapSlot(i.Id, i.Title, i.RoleSlug, i.Status))
            .ToList();

        lock (_gate)
        {
            _adventureRoadmap = roadmap;
        }

        UpdateAdventureRoles(state);
        NotifyStateChanged();
    }

    // ── Status / budget display ────────────────────────────────────────────────

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Status rendering intentionally keeps all report sections in one method.")]
    private void PrintStatus(WorkspaceState state)
    {
        var report = _runtime.BuildStatusReport(state);

        var sb = new StringBuilder();
        sb.AppendLine($"[bold]Phase:[/] [cyan]{Markup.Escape(state.Phase.ToString())}[/]  " +
            $"[bold]Mode:[/] [cyan]{Markup.Escape(state.Runtime.ActiveModeSlug)}[/]  " +
            $"[bold]Max-iter:[/] {state.Runtime.DefaultMaxIterations}  " +
            $"[bold]Max-sub:[/] {state.Runtime.DefaultMaxSubagents}");

        var issues = state.Issues.OrderBy(i => i.Id).ToList();
        if (issues.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[dim]# Role              Status      Title[/]");
            foreach (var issue in issues)
            {
                var sc = issue.Status switch
                {
                    ItemStatus.Done => "green",
                    ItemStatus.InProgress => "yellow",
                    ItemStatus.Blocked => "red",
                    _ => "dim"
                };
                var title = issue.Title.Length > 55 ? issue.Title[..52] + "..." : issue.Title;
                sb.AppendLine($"[dim]{issue.Id,3}[/] [cyan]{Markup.Escape(issue.RoleSlug),-16}[/] [{sc}]{issue.Status,-11}[/] {Markup.Escape(title)}");
            }
        }
        else
        {
            sb.AppendLine("[dim]No issues.[/]");
        }

        sb.AppendLine();
        sb.Append($"[bold]Budget:[/] {report.Budget.CreditsCommitted:0.##}/{report.Budget.TotalCreditCap} credits " +
            $"[dim]({report.Budget.TotalCreditCap - report.Budget.CreditsCommitted:0.##} remaining)[/]  " +
            $"premium {report.Budget.PremiumCreditsCommitted:0.##}/{report.Budget.PremiumCreditCap} " +
            $"[dim]({report.Budget.PremiumCreditCap - report.Budget.PremiumCreditsCommitted:0.##} remaining)[/]");

        if (report.RoleUsage.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(WorkspaceStatusPrinter.BuildRoleUsageMarkup(report.RoleUsage));
        }

        if (report.OpenQuestions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"\n[bold yellow]{report.OpenQuestions.Count} open question(s)[/]");
            foreach (var q in report.OpenQuestions)
            {
                var tag = q.IsBlocking ? "[yellow]blocking[/]" : "[dim]non-blocking[/]";
                sb.AppendLine($"  [dim]#{q.Id}[/] {tag} {Markup.Escape(q.Text)}");
            }
        }

        if (report.QueuedRuns.Count > 0)
        {
            sb.AppendLine();
            sb.Append($"[bold]{report.QueuedRuns.Count} queued/running run(s)[/]");
            foreach (var run in report.QueuedRuns)
                sb.AppendLine($"\n  [dim]#{run.Id}[/] issue [dim]#{run.IssueId}[/] [cyan]{Markup.Escape(run.RoleSlug)}[/] via {Markup.Escape(run.ModelName)}");
        }

        AddSystem(sb.ToString().TrimEnd(), "status");
    }

    private void PrintBudget(BudgetState budget)
    {
        AddLine($"[bold]Budget:[/] {budget.CreditsCommitted:0.##}/{budget.TotalCreditCap} credits " +
            $"[dim]({budget.TotalCreditCap - budget.CreditsCommitted:0.##} remaining)[/], " +
            $"premium {budget.PremiumCreditsCommitted:0.##}/{budget.PremiumCreditCap} " +
            $"[dim]({budget.PremiumCreditCap - budget.PremiumCreditsCommitted:0.##} remaining)[/]");
        if (budget.LifetimeCreditsCommitted > 0)
        {
            AddLine($"[dim]Lifetime: {budget.LifetimeCreditsCommitted + budget.CreditsCommitted:0.##} credits, " +
                $"premium {budget.LifetimePremiumCreditsCommitted + budget.PremiumCreditsCommitted:0.##}[/]");
        }
        AddLine($"Use [cyan]/budget --total <amount> --premium <amount>[/] to adjust caps.");
    }

    private void PrintQuestions(WorkspaceState state)
    {
        var report = _runtime.BuildStatusReport(state);
        var openQs = report.OpenQuestions.OrderBy(q => q.Id).ToList();
        if (openQs.Count == 0)
        {
            AddLine("No open questions.");
            return;
        }
        var sb = new StringBuilder();
        if (report.IsWaitingOnBlockingQuestion && report.OldestBlockingQuestionAge is { } stallAge)
        {
            sb.AppendLine($"[yellow]Stalled on user input[/] [dim](oldest blocking question asked {Markup.Escape(WorkspaceStatusPrinter.FormatQuestionAge(stallAge))})[/]");
        }
        foreach (var q in openQs)
        {
            sb.AppendLine(WorkspaceStatusPrinter.BuildQuestionLineMarkup(q, report.OpenQuestionAges));
        }
        AddSystem(sb.ToString().TrimEnd(), $"questions ({openQs.Count})");
    }

    private bool TryPrintArchitectSummary(WorkspaceState state)
    {
        var runs = state.AgentRuns
            .Where(r => string.Equals(r.RoleSlug, "architect", StringComparison.OrdinalIgnoreCase)
                && r.Status == AgentRunStatus.Completed
                && !string.IsNullOrWhiteSpace(r.Summary))
            .OrderByDescending(r => r.UpdatedAtUtc)
            .Take(1)
            .ToList();
        if (runs.Count == 0) return false;

        var sb = new StringBuilder();
        foreach (var run in runs)
        {
            var issue = state.Issues.FirstOrDefault(i => i.Id == run.IssueId);
            if (issue is not null) sb.AppendLine($"[bold]{Markup.Escape(issue.Title)}[/]");
            foreach (var summaryLine in run.Summary.Split('\n'))
                sb.AppendLine(summaryLine);
        }

        var created = state.Issues
            .Where(i => !i.IsPlanningIssue
                && !string.Equals(i.RoleSlug, "architect", StringComparison.OrdinalIgnoreCase)
                && i.Status != ItemStatus.Done)
            .OrderByDescending(i => i.Priority).ThenBy(i => i.Id)
            .ToList();
        if (created.Count > 0)
        {
            sb.AppendLine($"\n[bold]Execution issues created ({created.Count}):[/]");
            foreach (var iss in created)
                sb.AppendLine($"  [dim]#{iss.Id}[/] [[cyan]{Markup.Escape(iss.RoleSlug)}[/]] {Markup.Escape(iss.Title)}");
        }

        sb.Append($"\nUse [cyan]/approve[/] to begin execution or type feedback to revise.");
        AddSystem(sb.ToString().TrimEnd(), "architect summary");
        return true;
    }

    private void PrintLoopResult(LoopResult result)
    {
        AddLine($"Loop state: {Markup.Escape(result.State)}");
        foreach (var run in result.QueuedRuns)
            AddLine($"Queued run [dim]#{run.RunId}[/] for issue [dim]#{run.IssueId}[/] ({Markup.Escape(run.RoleSlug)} via {Markup.Escape(run.ModelName)}): {Markup.Escape(run.Title)}");
    }

    // ── Update helpers ─────────────────────────────────────────────────────────

    private async Task NotifyAboutUpdateAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var status = await _toolUpdateService.CheckAsync(cts.Token);
            if (status.IsUpdateAvailable)
                AddHint($"Update available: [bold]{Markup.Escape(status.LatestVersion)}[/] (current {Markup.Escape(status.CurrentVersion)}). Run [cyan]/update[/] to install it.");
        }
        catch { /* non-critical */ }
    }

    private async Task HandleCheckUpdateAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var status = await _toolUpdateService.CheckAsync(cts.Token);
            if (status.IsUpdateAvailable)
                AddLine($"Update available: [bold]{Markup.Escape(status.LatestVersion)}[/] (current {Markup.Escape(status.CurrentVersion)}). Run [cyan]/update[/] to install it.");
            else
                AddLine($"OptionA.DevTeam is up to date ({Markup.Escape(status.CurrentVersion)}).");
        }
        catch (ToolUpdateUnavailableException ex) { AddLine(Markup.Escape(ex.Message)); }
        catch (HttpRequestException) { AddLine("Update check is unavailable right now."); }
        catch (TaskCanceledException) { AddLine("Update check timed out."); }
    }

    private async Task HandleUpdateAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var status = await _toolUpdateService.CheckAsync(cts.Token);
            if (!status.IsUpdateAvailable)
            {
                AddLine($"OptionA.DevTeam is already up to date ({Markup.Escape(status.CurrentVersion)}).");
                return;
            }
            var launch = _toolUpdateService.ScheduleGlobalUpdate(status.LatestVersion);
            AddLine($"Scheduling update to [bold]{Markup.Escape(status.LatestVersion)}[/] (current {Markup.Escape(status.CurrentVersion)}).");
            AddLine($"If the updater does not complete, run: [dim]{Markup.Escape(launch.ManualCommand)}[/]");
            AddLine("Closing the shell so the updater can replace the installed tool.");
            _requestExit();
        }
        catch (ToolUpdateUnavailableException ex) { AddLine(Markup.Escape(ex.Message)); }
        catch (HttpRequestException) { AddLine("Update check is unavailable right now."); }
        catch (TaskCanceledException) { AddLine("Update check timed out."); }
    }
    private bool TryLoadState(out WorkspaceState? state)
    {
        try { state = _store.Load(); return true; }
        catch (InvalidOperationException) { state = null; return false; }
        catch (IOException) { state = null; return false; }
        catch (UnauthorizedAccessException) { state = null; return false; }
        catch (System.Text.Json.JsonException) { state = null; return false; }
    }

    // ── IDisposable ────────────────────────────────────────────────────────────

    public void Dispose()
    {
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _keepAwake.Dispose();
    }
}
