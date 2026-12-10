using System.Text.Json;
using DependencyIntelligence.Core;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.PrAgent;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.RiskEngine.ApiSurface;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// ═══════════════════════════════════════════════════════════════
// Dependency Intelligence PR Agent
// Runs on pull requests in GitHub Actions or Azure Pipelines, or locally.
//
// Usage: dep-intel-pr-agent [diff-dir] [--json] [--block-on-high-risk]
//                           [--repo <dir>] [--graph-snapshot <file>] [--config <file>]
//        dep-intel-pr-agent scan <repo-dir>... --export-snapshot <file>
//   diff-dir          Local mode: read *.diff files instead of asking git
//   --repo            Scan this directory to build the knowledge graph (local mode)
//   --graph-snapshot  Load an org-wide graph exported by the API (/api/graph/snapshot)
//   --config          Policy file (default: .dependency-intelligence.json): risk weights, auto-merge limit, labels
//   scan              Build an org-wide graph from several checked-out repos and save it as a snapshot
// ═══════════════════════════════════════════════════════════════

var exitCode = await RunAsync(args);
return exitCode;

static async Task<int> RunAsync(string[] args)
{
    var diffDir = args.Length > 0 && !args[0].StartsWith("--") && args[0] != "scan" ? args[0] : null;
    var blockOnHighRisk = args.Contains("--block-on-high-risk");
    var outputJson = args.Contains("--json");
    var repoDir = GetOption(args, "--repo");
    var snapshotPath = GetOption(args, "--graph-snapshot") ?? Env("DEPINTEL_GRAPH_SNAPSHOT");

    // Optional policy file: risk weights, auto-merge limit, labels
    PolicyFile policyFile;
    try
    {
        policyFile = PolicyFile.Load(GetOption(args, "--config") ?? PolicyFile.DefaultFileName);
    }
    catch (FormatException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }

    var policy = policyFile.ToPolicy();
    if (Env("DEPINTEL_APPLY_LABELS") is { } applyLabels)
        policy.ApplyLabels = !applyLabels.Equals("false", StringComparison.OrdinalIgnoreCase);
    if (Env("DEPINTEL_API_DIFF") is { } apiDiff)
        policy.ApiDiffEnabled = !apiDiff.Equals("false", StringComparison.OrdinalIgnoreCase);
    if (Env("DEPINTEL_POST_COMMENT") is { } postComment)
        policy.PostComment = !postComment.Equals("false", StringComparison.OrdinalIgnoreCase);

    // Configure services
    var services = new ServiceCollection();
    services.AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Information));
    services.AddSingleton(policyFile.RiskEngine);
    services.AddSingleton(policy);
    services.AddSingleton<KnowledgeGraphService>();
    services.AddSingleton<IKnowledgeGraphService>(sp => sp.GetRequiredService<KnowledgeGraphService>());
    services.AddHttpClient<IVulnerabilityService, OsvVulnerabilityService>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence-PrAgent/1.0");
    });
    services.AddHttpClient<NuGetApiSurfaceComparer>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence-PrAgent/1.0");
    });
    services.AddHttpClient<MavenApiSurfaceComparer>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence-PrAgent/1.0");
    });
    if (policy.ApiDiffEnabled && policy.ApiDiffMaxPackages > 0)
    {
        // NuGet and Maven packages share one budget; each comparer ignores ecosystems that are not its own
        services.AddSingleton<IApiSurfaceComparer>(sp => new BudgetedApiSurfaceComparer(
            new CompositeApiSurfaceComparer(
                sp.GetRequiredService<NuGetApiSurfaceComparer>(),
                sp.GetRequiredService<MavenApiSurfaceComparer>()),
            policy.ApiDiffMaxPackages,
            sp.GetRequiredService<ILogger<Program>>()));
    }
    services.AddSingleton<IRiskEngineService>(sp => new RiskEngineService(
        sp.GetRequiredService<IKnowledgeGraphService>(),
        sp.GetRequiredService<IVulnerabilityService>(),
        sp.GetRequiredService<ILogger<RiskEngineService>>(),
        historyStore: null,
        options: sp.GetRequiredService<RiskEngineOptions>(),
        apiSurfaceComparer: sp.GetService<IApiSurfaceComparer>()));
    services.AddSingleton<PrDiffAnalyzer>();
    services.AddSingleton<RepositoryScanner>();
    services.AddSingleton<PrAnalysisOrchestrator>();
    services.AddHttpClient<PrCommentReporter>();
    services.AddHttpClient<GitHubPrReporter>();
    var sp = services.BuildServiceProvider();

    var logger = sp.GetRequiredService<ILogger<Program>>();

    if (args.Length > 0 && args[0] == "scan")
        return await ScanOrgAsync(sp, logger, args);

    // Detect the CI platform from the environment the runner provides
    var isGitHub = string.Equals(Env("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
    var orgUrl = Env("SYSTEM_COLLECTIONURI");
    var project = Env("SYSTEM_TEAMPROJECT");
    var azureRepoId = Env("BUILD_REPOSITORY_ID");
    var prIdStr = Env("SYSTEM_PULLREQUEST_PULLREQUESTID");
    var accessToken = Env("SYSTEM_ACCESSTOKEN");
    var isAzure = !isGitHub && orgUrl is not null;

    var sourceBranch = isGitHub ? Env("GITHUB_HEAD_REF") : Env("SYSTEM_PULLREQUEST_SOURCEBRANCH");
    var targetBranch = NormalizeBranch(isGitHub ? Env("GITHUB_BASE_REF") : Env("SYSTEM_PULLREQUEST_TARGETBRANCH")) ?? "main";

    logger.LogInformation("╔══════════════════════════════════════════════════╗");
    logger.LogInformation("║   Dependency Intelligence PR Agent v1.0         ║");
    logger.LogInformation("╚══════════════════════════════════════════════════╝");
    logger.LogInformation("");

    // Optional org-wide graph from the API, so blast radius covers more than this repository
    if (snapshotPath is not null)
    {
        var snapshot = await JsonGraphSnapshotStore.LoadAsync(snapshotPath);
        if (snapshot is null)
            logger.LogWarning("Graph snapshot {Path} not found; continuing without it", snapshotPath);
        else
            sp.GetRequiredService<KnowledgeGraphService>().ImportSnapshot(snapshot);
    }

    // Gather file diffs
    List<PrFileDiff> fileDiffs;

    if (diffDir is not null && Directory.Exists(diffDir))
    {
        // Local mode: read diff files from a directory
        logger.LogInformation("Running in local mode: reading diffs from {Dir}", diffDir);
        fileDiffs = ReadLocalDiffs(diffDir);
    }
    else
    {
        // Pipeline mode: get diffs via git
        logger.LogInformation("Running in pipeline mode: PR #{PrId} ({Source} → {Target})",
            prIdStr ?? "?", sourceBranch ?? "?", targetBranch);
        fileDiffs = await GetGitDiffsAsync(targetBranch, logger);
    }

    if (fileDiffs.Count == 0)
    {
        logger.LogInformation("No dependency-related files changed. Exiting.");
        if (isGitHub) GitHubPrReporter.WriteWorkflowOutputs(new PrAnalysisReport());
        if (isAzure) Console.WriteLine("##vso[task.complete result=Succeeded;]No dependency changes detected.");
        return 0;
    }

    logger.LogInformation("Found {Count} dependency-related files to analyze", fileDiffs.Count);

    // Build the graph from the repository as it is on the target branch, so each change is scored
    // against what is currently deployed rather than against an empty graph
    await ScanRepositoryAsync(sp, logger, repoDir, diffDir is null, targetBranch,
        repositoryId: azureRepoId ?? Env("GITHUB_REPOSITORY"),
        repositoryName: Env("BUILD_REPOSITORY_NAME") ?? Env("GITHUB_REPOSITORY"));

    // Run analysis
    var orchestrator = sp.GetRequiredService<PrAnalysisOrchestrator>();
    var report = await orchestrator.AnalyzeAsync(fileDiffs);

    // Output results
    if (outputJson)
    {
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
    }
    else
    {
        PrintConsoleReport(report, logger);
    }

    // Report back to the platform
    if (isGitHub)
    {
        await ReportToGitHubAsync(sp, logger, report, policy);
    }
    else if (isAzure && project is not null && azureRepoId is not null
        && prIdStr is not null && int.TryParse(prIdStr, out var prId) && accessToken is not null)
    {
        var reporter = sp.GetRequiredService<PrCommentReporter>();
        reporter.Configure(orgUrl!, project, azureRepoId, prId, accessToken);

        if (policy.PostComment)
        {
            await reporter.PostAnalysisReportAsync(report);
            await reporter.PostStatusAsync(report);
        }
    }

    // Set pipeline variables for downstream tasks
    if (isAzure)
    {
        Console.WriteLine($"##vso[task.setvariable variable=DepIntel.RiskLevel]{report.OverallRisk}");
        Console.WriteLine($"##vso[task.setvariable variable=DepIntel.ChangeCount]{report.Changes.Count}");
        Console.WriteLine($"##vso[task.setvariable variable=DepIntel.ShouldBlock]{report.ShouldBlock}");
        Console.WriteLine($"##vso[task.setvariable variable=DepIntel.MergeSignal]{report.MergeSignal.ToOutputValue()}");
    }

    // Determine exit code
    if (report.ShouldBlock && blockOnHighRisk)
    {
        logger.LogError("❌ BLOCKING: Critical dependency risk detected. PR requires manual approval.");
        if (isAzure) Console.WriteLine("##vso[task.complete result=Failed;]Critical dependency risk - PR blocked.");
        if (isGitHub) GitHubPrReporter.WriteAnnotation("error", "Critical dependency risk detected. This PR requires manual approval.");
        return 1;
    }

    if (report.OverallRisk >= RiskLevel.High)
    {
        logger.LogWarning("⚠️ High dependency risk detected. Review recommended before merging.");
        if (isAzure) Console.WriteLine("##vso[task.complete result=SucceededWithIssues;]High dependency risk detected.");
        if (isGitHub) GitHubPrReporter.WriteAnnotation("warning", "High dependency risk detected. Review recommended before merging.");
        return 0;
    }

    logger.LogInformation("✅ Dependency analysis passed. Risk level: {Risk}", report.OverallRisk);
    if (isAzure) Console.WriteLine("##vso[task.complete result=Succeeded;]Dependency analysis passed.");
    return 0;
}

static async Task<int> ScanOrgAsync(IServiceProvider sp, ILogger logger, string[] args)
{
    var exportPath = GetOption(args, "--export-snapshot");
    var directories = args.Skip(1).Where(a => !a.StartsWith("--") && a != exportPath).ToList();

    if (exportPath is null || directories.Count == 0)
    {
        Console.Error.WriteLine("Usage: dep-intel-pr-agent scan <repo-dir>... --export-snapshot <file>");
        return 2;
    }

    var graph = sp.GetRequiredService<KnowledgeGraphService>();

    // Add to an existing snapshot so repositories can be scanned in several runs
    if (await JsonGraphSnapshotStore.LoadAsync(exportPath) is { } existing)
        graph.ImportSnapshot(existing);

    var scanner = sp.GetRequiredService<RepositoryScanner>();
    var scanned = 0;
    foreach (var directory in directories)
    {
        if (!Directory.Exists(directory))
        {
            logger.LogWarning("Skipping {Directory}: not a directory", directory);
            continue;
        }

        var name = Path.GetFileName(Path.GetFullPath(directory));
        await scanner.ScanAsync(new DirectoryFileSource(directory), name, name);
        scanned++;
    }

    await JsonGraphSnapshotStore.SaveAsync(exportPath, graph.ExportSnapshot());
    logger.LogInformation("Saved snapshot with {Repos} repositories and {Nodes} packages to {Path}",
        graph.RepositoryCount, graph.NodeCount, exportPath);
    logger.LogInformation("Use it in pull requests with --graph-snapshot {Path}", exportPath);
    return scanned > 0 ? 0 : 1;
}

static async Task ScanRepositoryAsync(
    IServiceProvider sp, ILogger logger, string? repoDir, bool useGitBase, string targetBranch,
    string? repositoryId, string? repositoryName)
{
    var fallbackName = Path.GetFileName(Path.GetFullPath(repoDir ?? "."));
    var id = repositoryId ?? fallbackName;
    var name = repositoryName ?? fallbackName;

    IRepositoryFileSource? source = null;
    if (repoDir is not null)
        source = new DirectoryFileSource(repoDir);
    else if (useGitBase)
        source = new GitRefFileSource($"origin/{targetBranch}");

    if (source is null) return;

    try
    {
        var result = await sp.GetRequiredService<RepositoryScanner>().ScanAsync(source, id, name);
        if (result.Packages == 0)
            logger.LogWarning("Scan found no packages on the target branch; every change will be treated as new");
    }
    catch (Exception ex)
    {
        // A failed scan only reduces context; the PR is still analyzed
        logger.LogWarning(ex, "Could not scan the repository; continuing without graph context");
    }
}

static async Task ReportToGitHubAsync(IServiceProvider sp, ILogger logger, PrAnalysisReport report, PrPolicy policy)
{
    GitHubPrReporter.WriteWorkflowOutputs(report);

    var token = Env("GITHUB_TOKEN");
    var repository = Env("GITHUB_REPOSITORY");
    var prNumber = GitHubPrReporter.ResolvePullRequestNumber();

    if (token is null || repository is null || prNumber is null)
    {
        logger.LogInformation("Skipping PR comment (needs GITHUB_TOKEN, GITHUB_REPOSITORY and a pull_request event)");
        return;
    }

    var reporter = sp.GetRequiredService<GitHubPrReporter>();
    reporter.Configure(Env("GITHUB_API_URL") ?? "https://api.github.com", repository, prNumber.Value, token);
    if (policy.PostComment)
        await reporter.PostAnalysisReportAsync(report);
    if (policy.ApplyLabels)
        await reporter.ApplyRiskLabelAsync(report);
}

static string? Env(string name)
{
    var value = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrEmpty(value) ? null : value;
}

static string? GetOption(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

// Azure reports branches as refs/heads/main; git needs origin/main
static string? NormalizeBranch(string? branch)
    => branch?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? branch["refs/heads/".Length..] : branch;

static List<PrFileDiff> ReadLocalDiffs(string directory)
{
    var diffs = new List<PrFileDiff>();
    foreach (var file in Directory.GetFiles(directory, "*.diff", SearchOption.AllDirectories))
    {
        var originalPath = Path.GetFileNameWithoutExtension(file).Replace("__", "/");
        diffs.Add(new PrFileDiff
        {
            Path = originalPath,
            DiffContent = File.ReadAllText(file)
        });
    }
    return diffs;
}

static async Task<List<PrFileDiff>> GetGitDiffsAsync(string targetBranch, ILogger logger)
{
    var diffs = new List<PrFileDiff>();
    var range = $"origin/{targetBranch}...HEAD";

    // Get list of changed files
    var changedFiles = await GitCli.RunAsync("diff", "--name-only", range);
    if (changedFiles is null)
    {
        logger.LogWarning("Could not diff {Range}. Is the target branch fetched (fetch-depth: 0)?", range);
        return diffs;
    }

    var dependencyFiles = changedFiles
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(PrDiffAnalyzer.IsDependencyFile)
        .ToList();

    logger.LogInformation("Dependency files changed: {Files}", string.Join(", ", dependencyFiles));

    foreach (var file in dependencyFiles)
    {
        if (LockfileParser.IsLockfile(file))
        {
            // Lockfiles are compared as whole files: before (target branch) and after (this PR).
            // A missing side means the file was added or deleted.
            var baseContent = await GitCli.RunAsync("show", $"origin/{targetBranch}:{file}");
            var headContent = await GitCli.RunAsync("show", $"HEAD:{file}");
            diffs.Add(new PrFileDiff { Path = file, DiffContent = "", BaseContent = baseContent, HeadContent = headContent });
            continue;
        }

        var diffContent = await GitCli.RunAsync("diff", range, "--", file);
        if (diffContent is not null)
        {
            // Files with a real parser are also compared whole (target branch vs this PR); the diff stays as a fallback
            var wholeFile = ManifestParser.CanParse(file);
            diffs.Add(new PrFileDiff
            {
                Path = file,
                DiffContent = diffContent,
                BaseContent = wholeFile ? await GitCli.RunAsync("show", $"origin/{targetBranch}:{file}") : null,
                HeadContent = wholeFile ? await GitCli.RunAsync("show", $"HEAD:{file}") : null
            });
        }
    }

    return diffs;
}

static void PrintConsoleReport(PrAnalysisReport report, ILogger logger)
{
    var riskEmoji = report.OverallRisk switch
    {
        RiskLevel.Critical => "🔴",
        RiskLevel.High => "🟠",
        RiskLevel.Medium => "🟡",
        _ => "🟢"
    };

    logger.LogInformation("");
    logger.LogInformation("═══════════════════════════════════════════════════");
    logger.LogInformation("  ANALYSIS RESULTS");
    logger.LogInformation("═══════════════════════════════════════════════════");
    logger.LogInformation("  Overall Risk:     {Emoji} {Risk}", riskEmoji, report.OverallRisk);
    logger.LogInformation("  Changes:          {Count}", report.Changes.Count);
    logger.LogInformation("  Affected Teams:   {Teams}", string.Join(", ", report.AffectedTeams));
    logger.LogInformation("  Affected Repos:   {Count}", report.AffectedRepoCount);
    logger.LogInformation("  Merge signal:     {Signal}", report.MergeSignal.ToOutputValue());
    logger.LogInformation("═══════════════════════════════════════════════════");
    logger.LogInformation("");

    foreach (var change in report.Changes)
    {
        var icon = change.Change.ChangeType switch
        {
            ChangeType.Upgraded => "⬆️",
            ChangeType.Added => "➕",
            ChangeType.Removed => "➖",
            _ => "🔄"
        };
        var version = change.Change.ChangeType == ChangeType.Upgraded
            ? $"{change.Change.OldVersion} → {change.Change.NewVersion}"
            : change.Change.NewVersion ?? change.Change.OldVersion ?? "";
        var risk = change.Risk?.Level.ToString() ?? "Unknown";

        logger.LogInformation("  {Icon} {Package} {Version} [{Risk}]", icon, change.Change.PackageName, version, risk);
    }

    if (report.Recommendations.Count > 0)
    {
        logger.LogInformation("");
        logger.LogInformation("  Recommendations:");
        foreach (var rec in report.Recommendations)
            logger.LogInformation("    💡 {Rec}", rec);
    }

    logger.LogInformation("");
    logger.LogInformation("  {Disclaimer}", Disclaimer.Short);
    logger.LogInformation("");
}

// Required for top-level statement partial class access
public partial class Program { }
