using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// Orchestrates the PR dependency analysis:
/// 1. Read the changes: manifests (parsed whole, before and after) and lockfiles (compared whole, so transitive
///    packages are included), falling back to the diff where a file cannot be parsed whole
/// 2. Score each change with the risk engine (version signals, OSV advisories, public API comparison, blast radius)
/// 3. Analyze the impact of upgrades on the repositories in the graph
/// 4. Derive recommendations, a suggested rollout strategy and a merge signal for automation
/// </summary>
public sealed class PrAnalysisOrchestrator
{
    private readonly PrDiffAnalyzer _diffAnalyzer;
    private readonly IRiskEngineService _riskEngine;
    private readonly IKnowledgeGraphService _graph;
    private readonly PrPolicy _policy;

    /// <summary>
    /// Upper bound on concurrent risk lookups (each may call OSV) so a big lockfile update stays fast
    /// without hammering the API.
    private const int MaxParallelAnalyses = 8;

    private readonly ILogger<PrAnalysisOrchestrator> _logger;

    public PrAnalysisOrchestrator(
        PrDiffAnalyzer diffAnalyzer,
        IRiskEngineService riskEngine,
        IKnowledgeGraphService graph,
        ILogger<PrAnalysisOrchestrator> logger,
        PrPolicy? policy = null)
    {
        _diffAnalyzer = diffAnalyzer;
        _riskEngine = riskEngine;
        _graph = graph;
        _logger = logger;
        _policy = policy ?? new PrPolicy();
    }

    /// <summary>
    /// Analyze all dependency changes from PR file diffs.
    /// </summary>
    public async Task<PrAnalysisReport> AnalyzeAsync(IReadOnlyList<PrFileDiff> fileDiffs)
    {
        _logger.LogInformation("Analyzing {FileCount} changed files for dependency changes", fileDiffs.Count);

        // Step 1: Extract dependency changes from manifests (diffs) and lockfiles (before/after comparison)
        var manifestChanges = new List<DependencyChange>();
        var lockfileChanges = new List<DependencyChange>();
        var warnings = new List<string>();

        foreach (var file in fileDiffs.Where(f => PrDiffAnalyzer.IsDependencyFile(f.Path)))
        {
            if (LockfileParser.IsLockfile(file.Path))
            {
                if (file.BaseContent is null && file.HeadContent is null)
                {
                    warnings.Add($"{file.Path}: lockfiles can only be analyzed when the agent runs inside the git checkout (not from diff files)");
                    continue;
                }

                try
                {
                    var changes = LockfileComparer.Compare(file.Path, file.BaseContent, file.HeadContent);
                    lockfileChanges.AddRange(changes);
                    _logger.LogDebug("Found {Count} resolved-package changes in {File}", changes.Count, file.Path);
                }
                catch (FormatException ex)
                {
                    _logger.LogWarning(ex, "Could not parse lockfile {File}", file.Path);
                    warnings.Add($"{file.Path}: could not be analyzed ({ex.Message})");
                }
            }
            else
            {
                IReadOnlyList<DependencyChange> changes;

                if (ManifestParser.CanParse(file.Path) && (file.BaseContent is not null || file.HeadContent is not null))
                {
                    // Parse the file before and after the change: exact for single-line files, reformatting and multi-line elements
                    try
                    {
                        var before = file.BaseContent is null ? [] : ManifestParser.Parse(file.Path, file.BaseContent);
                        var after = file.HeadContent is null ? [] : ManifestParser.Parse(file.Path, file.HeadContent);
                        changes = PackageSetComparer.Compare(before, after);
                    }
                    catch (FormatException ex)
                    {
                        _logger.LogWarning(ex, "Could not parse {File} as a whole; falling back to reading its diff", file.Path);
                        warnings.Add($"{file.Path}: could not be parsed as a whole ({ex.Message}); results come from its diff and may be incomplete");
                        changes = _diffAnalyzer.AnalyzeDiff(file.Path, file.DiffContent);
                    }
                }
                else
                {
                    changes = _diffAnalyzer.AnalyzeDiff(file.Path, file.DiffContent);
                }

                manifestChanges.AddRange(changes);
                _logger.LogDebug("Found {Count} dependency changes in {File}", changes.Count, file.Path);
            }
        }

        // A lockfile records the exact resolved version, so it wins over the manifest's version range for the same package
        var resolved = lockfileChanges.Select(c => (c.Ecosystem.ToLowerInvariant(), c.PackageName.ToLowerInvariant())).ToHashSet();
        var allChanges = lockfileChanges
            .Concat(manifestChanges.Where(c => !resolved.Contains((c.Ecosystem.ToLowerInvariant(), c.PackageName.ToLowerInvariant()))))
            .ToList();

        if (allChanges.Count == 0)
        {
            _logger.LogInformation("No dependency changes detected in this PR");

            // Never let "0 changes" look like "checked and clean" when dependency files did change.
            // A more specific warning (malformed file, needs git contents) already explains the gap, so do not repeat it.
            var changedFiles = fileDiffs.Where(f => PrDiffAnalyzer.IsDependencyFile(f.Path)).Select(f => f.Path).ToList();
            if (changedFiles.Count > 0 && warnings.Count == 0)
            {
                warnings.Add($"{changedFiles.Count} dependency file(s) changed ({string.Join(", ", changedFiles.Take(5))}{(changedFiles.Count > 5 ? ", ..." : "")}), "
                    + "but no package was added, removed or moved to a different version. "
                    + "Versions defined through build properties or non-version specifiers (workspace:, file:, git+) are not analyzed.");
            }

            return new PrAnalysisReport { OverallRisk = RiskLevel.Low, Warnings = warnings };
        }

        _logger.LogInformation("Detected {Count} total dependency changes ({Locked} from lockfiles)", allChanges.Count, lockfileChanges.Count);

        // Step 2: Analyze each change. Large lockfile updates can touch hundreds of packages, so run a few at a time.
        var analyzedChanges = new List<AnalyzedChange>();
        var allRiskFactors = new List<string>();
        var allAffectedTeams = new HashSet<string>();
        var allAffectedRepos = new HashSet<string>();
        double maxBlastRadius = 0;
        var maxRisk = RiskLevel.Low;

        using var throttle = new SemaphoreSlim(MaxParallelAnalyses);
        var analyses = await Task.WhenAll(allChanges.Select(async change =>
        {
            await throttle.WaitAsync();
            try { return await AnalyzeChangeAsync(change); }
            finally { throttle.Release(); }
        }));

        foreach (var analyzed in analyses)
        {
            analyzedChanges.Add(analyzed);

            if (analyzed.Risk is not null)
            {
                if (analyzed.Risk.Level > maxRisk) maxRisk = analyzed.Risk.Level;
                // Name the package so a factor in a long list can be traced to its change
                allRiskFactors.AddRange(analyzed.Risk.RiskFactors.Select(f => $"`{analyzed.Change.PackageName}`: {f}"));
                maxBlastRadius = Math.Max(maxBlastRadius, analyzed.Risk.BlastRadius);
            }

            if (analyzed.Impact is not null)
            {
                foreach (var team in analyzed.Impact.AffectedTeams)
                    allAffectedTeams.Add(team);
                foreach (var repo in analyzed.Impact.AffectedRepositories)
                    allAffectedRepos.Add(repo);
            }
        }

        // Step 3: Generate recommendations
        var recommendations = GenerateRecommendations(analyzedChanges, maxRisk);

        // Step 4: Suggest rollout strategy
        var suggestedStrategy = maxRisk switch
        {
            RiskLevel.Critical => RolloutStrategy.Canary,
            RiskLevel.High => RolloutStrategy.RiskBased,
            RiskLevel.Medium => RolloutStrategy.Sequential,
            _ => (RolloutStrategy?)null
        };

        // Step 5: Determine if PR should be blocked
        var shouldBlock = maxRisk >= RiskLevel.Critical;

        var (mergeSignal, mergeReasons) = DetermineMergeSignal(analyzedChanges, maxRisk, shouldBlock, _policy);

        var report = new PrAnalysisReport
        {
            OverallRisk = maxRisk,
            Changes = analyzedChanges,
            AffectedTeams = allAffectedTeams.ToList(),
            AffectedRepoCount = allAffectedRepos.Count,
            BlastRadius = maxBlastRadius,
            RiskFactors = allRiskFactors.Distinct().ToList(),
            Recommendations = recommendations,
            SuggestedRolloutStrategy = suggestedStrategy,
            ShouldBlock = shouldBlock,
            MergeSignal = mergeSignal,
            MergeReasons = mergeReasons,
            Warnings = warnings
        };

        _logger.LogInformation("PR Analysis complete: {Risk} risk, {Changes} changes, {Teams} teams affected, merge signal {Signal}",
            report.OverallRisk, report.Changes.Count, report.AffectedTeams.Count, report.MergeSignal.ToOutputValue());

        return report;
    }

    /// <summary>
    /// Turns an analysis into a signal automation can act on. "Low risk" is deliberately hard to earn:
    /// the overall level must be within policy and no change may be a new dependency, a downgrade, a major
    /// bump, carry a known advisory, or have unassessed security data. Anything else needs a person.
    /// </summary>
    public static (MergeSignal Signal, List<string> Reasons) DetermineMergeSignal(
        IReadOnlyList<AnalyzedChange> changes, RiskLevel maxRisk, bool shouldBlock, PrPolicy policy)
    {
        var reasons = new List<string>();

        if (changes.Count == 0)
            return (MergeSignal.None, reasons);

        if (shouldBlock)
        {
            reasons.Add("Critical overall risk");
            return (MergeSignal.Blocked, reasons);
        }

        if (maxRisk > policy.AutoMergeMaxRisk)
            reasons.Add($"Overall risk is {maxRisk}, above the {policy.AutoMergeMaxRisk} limit for a low-risk signal");

        foreach (var analyzed in changes)
        {
            var name = analyzed.Change.PackageName;

            // A new transitive dependency is routine churn when it has no findings of its own;
            // a new direct dependency is a decision someone should make on purpose
            if (analyzed.Change.ChangeType == ChangeType.Added && analyzed.Change.IsTransitive != true)
                reasons.Add($"{name}: new dependency");
            if (analyzed.Change.ChangeType == ChangeType.Downgraded)
                reasons.Add($"{name}: downgrade");

            var risk = analyzed.Risk;
            if (risk is null) continue;

            // A major bump needs a person even when no API was removed: behavior can change without any signature changing
            if (risk.MajorVersionBump)
                reasons.Add($"{name}: major version bump");
            if (risk.ApiBreaking == true)
                reasons.Add($"{name}: public API members removed or changed");
            if (risk.AdvisoryIds.Count > 0)
                reasons.Add($"{name}: known advisories ({string.Join(", ", risk.AdvisoryIds.Take(3))})");
            if (risk.RiskFactors.Any(f => f.Contains("security risk not assessed")))
                reasons.Add($"{name}: security data unavailable");
        }

        return reasons.Count == 0 ? (MergeSignal.LowRisk, reasons) : (MergeSignal.NeedsReview, reasons);
    }

    private async Task<AnalyzedChange> AnalyzeChangeAsync(DependencyChange change)
    {
        RiskScore? risk = null;
        ImpactAnalysis? impact = null;

        // Removals carry no target version, so there is nothing to score
        if (change.NewVersion is not null)
        {
            var (node, wasKnown) = await ResolveNodeAsync(change);

            risk = await _riskEngine.ComputeRiskAsync(node.Id, change.NewVersion);
            if (!wasKnown)
            {
                risk.RiskFactors.Add(change.ChangeType == ChangeType.Added
                    ? change.IsTransitive == true
                        ? "New transitive dependency: no usage history in the knowledge graph"
                        : "New dependency: no usage history in the knowledge graph"
                    : "Package was not in the knowledge graph before this PR");
            }

            if (change.OldVersion is not null)
            {
                impact = await _riskEngine.AnalyzeImpactAsync(node.Id, change.OldVersion, change.NewVersion);
            }
        }

        return new AnalyzedChange
        {
            Change = change,
            Risk = risk,
            Impact = impact
        };
    }

    /// <summary>
    /// Finds the graph node for a changed package, preferring the node at the version the PR is moving
    /// away from. Packages the graph has never seen are registered so they still get real scoring
    /// (including vulnerability lookup) instead of a canned heuristic.
    /// </summary>
    private async Task<(DependencyNode Node, bool WasKnown)> ResolveNodeAsync(DependencyChange change)
    {
        var candidates = (await _graph.SearchNodesAsync(change.PackageName, change.Ecosystem))
            .Where(n => string.Equals(n.Name, change.PackageName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var existing = candidates.FirstOrDefault(n => n.Version == change.OldVersion) ?? candidates.FirstOrDefault();
        if (existing is not null)
            return (existing, true);

        // The node's version is the "current" version the risk engine compares the target against
        var currentVersion = change.OldVersion ?? change.NewVersion!;
        var node = new DependencyNode
        {
            Id = NodeIds.For(change.Ecosystem, change.PackageName, currentVersion),
            Name = change.PackageName,
            Version = currentVersion,
            Ecosystem = change.Ecosystem
        };
        await _graph.AddNodeAsync(node);
        return (node, false);
    }

    private static List<string> GenerateRecommendations(List<AnalyzedChange> changes, RiskLevel maxRisk)
    {
        var recommendations = new List<string>();

        if (maxRisk >= RiskLevel.High)
            recommendations.Add("Consider splitting this PR to isolate high-risk dependency changes");

        var majorBumps = changes.Where(c => c.Risk?.MajorVersionBump == true || c.Risk?.ApiBreaking == true).ToList();
        if (majorBumps.Count > 0)
            recommendations.Add($"Major version bumps or public API changes detected ({string.Join(", ", majorBumps.Select(c => c.Change.PackageName))}). Review the release notes for breaking changes.");

        var unassessed = changes.Where(c => c.Risk?.RiskFactors.Any(f => f.Contains("security risk not assessed")) == true).ToList();
        if (unassessed.Count > 0)
            recommendations.Add($"Vulnerability data was unavailable for {string.Join(", ", unassessed.Select(c => c.Change.PackageName))}. Check these manually.");

        if (changes.Count > 5)
            recommendations.Add("Large number of dependency changes. Consider batching upgrades by risk level.");

        var highBlast = changes.Where(c => c.Risk?.BlastRadius > 0.3).ToList();
        if (highBlast.Count > 0)
            recommendations.Add($"High blast radius: {string.Join(", ", highBlast.Select(c => c.Change.PackageName))} affect many downstream repos. Coordinate rollout.");

        if (recommendations.Count == 0)
            recommendations.Add("All changes appear low-risk. Proceed with standard review.");

        return recommendations;
    }
}

/// <summary>
/// Represents a file diff from the PR.
/// </summary>
public sealed class PrFileDiff
{
    public required string Path { get; init; }
    public required string DiffContent { get; init; }

    /// <summary>
    /// For lockfiles only: the file on the target branch (null if it did not exist) and in the pull request
    /// (null if it was deleted). Lockfiles are compared as whole files because their diffs are not self-describing.
    /// </summary>
    public string? BaseContent { get; init; }
    public string? HeadContent { get; init; }
}
