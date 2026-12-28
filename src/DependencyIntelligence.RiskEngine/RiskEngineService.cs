using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.RiskEngine;

/// <summary>
/// Risk engine for dependency upgrade scoring and impact analysis.
/// Combines graph topology, OSV vulnerability data, version-delta heuristics and, when an
/// <see cref="IApiSurfaceComparer"/> is supplied, evidence from comparing the public API of the two versions.
/// Every computed score is recorded in an <see cref="IRiskHistoryStore"/>.
/// </summary>
public sealed class RiskEngineService : IRiskEngineService
{
    private readonly IKnowledgeGraphService _graph;
    private readonly IVulnerabilityService? _vulnerabilityService;
    private readonly IRiskHistoryStore _history;
    private readonly RiskEngineOptions _weights;
    private readonly IApiSurfaceComparer? _apiSurface;
    private readonly ILogger<RiskEngineService> _logger;

    public RiskEngineService(IKnowledgeGraphService graph, ILogger<RiskEngineService> logger)
        : this(graph, null, logger) { }

    public RiskEngineService(
        IKnowledgeGraphService graph,
        IVulnerabilityService? vulnerabilityService,
        ILogger<RiskEngineService> logger,
        IRiskHistoryStore? historyStore = null,
        RiskEngineOptions? options = null,
        IApiSurfaceComparer? apiSurfaceComparer = null)
    {
        _graph = graph;
        _vulnerabilityService = vulnerabilityService;
        _history = historyStore ?? new InMemoryRiskHistoryStore();
        _weights = (options ?? new RiskEngineOptions()).Normalized();
        _apiSurface = apiSurfaceComparer;
        _logger = logger;
    }

    public async Task<RiskScore> ComputeRiskAsync(string nodeId, string targetVersion)
    {
        var node = await _graph.GetNodeAsync(nodeId);
        var dependents = await _graph.GetDependentsAsync(nodeId, includeTransitive: true);
        var repos = await _graph.GetAffectedRepositoriesAsync(nodeId);

        var versionRisk = ComputeBreakingChangeRisk(node?.Version, targetVersion);
        var majorBump = versionRisk > 0.5;
        var breakingChangeRisk = versionRisk;

        // Evidence from the packages themselves beats the version number: a major bump that removed nothing
        // is much less likely to break callers, and a patch that removed an API is a semver violation.
        var apiDiff = await CompareApiSurfaceAsync(node, targetVersion);
        if (apiDiff is not null)
        {
            if (apiDiff.IsBreaking)
                breakingChangeRisk = Math.Max(versionRisk, 0.9);
            else if (majorBump)
                breakingChangeRisk = 0.3; // not 0: behavior can change without any signature changing
        }

        // Real security risk from OSV if available, otherwise heuristic baseline
        var security = await ComputeSecurityRiskAsync(node, targetVersion);
        var securityRisk = security.Risk;

        var stabilityRisk = ComputeStabilityRisk(node);
        var complexityRisk = ComputeComplexityRisk(dependents.Count);
        var blastRadius = repos.Count > 0 ? Math.Min(1.0, repos.Count / 50.0) : 0.0;

        var overall = (breakingChangeRisk * _weights.BreakingChangeWeight)
                    + (securityRisk * _weights.SecurityWeight)
                    + (stabilityRisk * _weights.StabilityWeight)
                    + (complexityRisk * _weights.ComplexityWeight)
                    + (blastRadius * _weights.BlastRadiusWeight);

        var riskFactors = new List<string>();
        if (apiDiff is { IsBreaking: true })
        {
            var sample = string.Join("; ", apiDiff.Removed.Take(3).Select(Describe));
            riskFactors.Add($"Public API changed: {apiDiff.Removed.Count} member(s) removed or changed ({apiDiff.Framework}), e.g. {sample}");
        }
        else if (majorBump && apiDiff is not null)
        {
            riskFactors.Add($"Major version bump, but no public API members were removed or changed ({apiDiff.Framework}). Behavior changes cannot be detected this way");
        }
        else if (majorBump)
        {
            riskFactors.Add("Major version bump detected");
        }
        if (dependents.Count > 20) riskFactors.Add($"High fan-in: {dependents.Count} dependents");
        if (repos.Count > 10) riskFactors.Add($"Wide blast radius: {repos.Count} repos affected");
        if (stabilityRisk > 0.5) riskFactors.Add("Package has not been updated recently");
        if (securityRisk > 0.3) riskFactors.Add($"Known vulnerabilities detected (security risk: {securityRisk:P0})");
        if (security.Notice is not null) riskFactors.Add(security.Notice);
        if (security.AdvisoryIds is { Count: > 0 } advisoryIds)
        {
            var shown = string.Join(", ", advisoryIds.Take(3)) + (advisoryIds.Count > 3 ? $" and {advisoryIds.Count - 3} more" : "");
            riskFactors.Add(security.SuggestedMinimumVersion is { } fix
                ? $"Advisories on {targetVersion}: {shown}. Upgrading to {fix} or later clears them"
                : $"Advisories on {targetVersion}: {shown}. The advisory data names no fixed version above {targetVersion}");
        }

        // Known serious advisories set a minimum level; the weighted average can only raise it further
        if (security.MinimumLevel is { } floor && ClassifyRisk(overall) < floor)
        {
            overall = VulnerabilityScoring.MinimumScore(floor);
            riskFactors.Add($"Risk level raised to at least {floor} because of known vulnerabilities in {targetVersion}");
        }

        var score = new RiskScore
        {
            Id = $"risk-{nodeId}-{targetVersion}-{DateTimeOffset.UtcNow.Ticks}",
            TargetNodeId = nodeId,
            OverallScore = Math.Clamp(overall, 0, 1),
            Level = ClassifyRisk(overall),
            BreakingChangeRisk = breakingChangeRisk,
            SecurityRisk = securityRisk,
            StabilityRisk = stabilityRisk,
            ComplexityRisk = complexityRisk,
            BlastRadius = blastRadius,
            MajorVersionBump = majorBump,
            ApiBreaking = apiDiff?.IsBreaking,
            AdvisoryIds = security.AdvisoryIds?.ToList() ?? [],
            SuggestedMinimumVersion = security.SuggestedMinimumVersion,
            RiskFactors = riskFactors,
            Weights = new RiskWeights
            {
                BreakingChange = _weights.BreakingChangeWeight,
                Security = _weights.SecurityWeight,
                Stability = _weights.StabilityWeight,
                Complexity = _weights.ComplexityWeight,
                BlastRadius = _weights.BlastRadiusWeight
            }
        };

        if (node is not null)
            node.LatestRiskScore = score;
        _history.Append(score);

        _logger.LogInformation("Computed risk for {NodeId}→{Version}: {Level} ({Score:P0})",
            nodeId, targetVersion, score.Level, score.OverallScore);

        return score;
    }

    public async Task<ImpactAnalysis> AnalyzeImpactAsync(string nodeId, string fromVersion, string toVersion)
    {
        var directDeps = await _graph.GetDependentsAsync(nodeId, includeTransitive: false);
        var allDeps = await _graph.GetDependentsAsync(nodeId, includeTransitive: true);
        var repos = await _graph.GetAffectedRepositoriesAsync(nodeId);
        var risk = await ComputeRiskAsync(nodeId, toVersion);

        var teams = repos.Select(r => r.Team).Where(t => t is not null).Distinct().ToList();
        var pipelines = repos.Select(r => r.BuildPipeline).Where(p => p is not null).Distinct().ToList();

        return new ImpactAnalysis
        {
            DependencyNodeId = nodeId,
            FromVersion = fromVersion,
            ToVersion = toVersion,
            DirectConsumers = directDeps.Count,
            TransitiveConsumers = allDeps.Count - directDeps.Count,
            AffectedRepositories = repos.Select(r => r.Name).ToList(),
            AffectedTeams = teams!,
            AffectedPipelines = pipelines!,
            AggregateRisk = risk
        };
    }

    public Task<IReadOnlyList<RiskScore>> GetHistoricalRiskAsync(string nodeId, int count = 10)
    {
        return Task.FromResult(_history.GetRecent(nodeId, count));
    }

    public Task<bool> PredictBreakingChangeAsync(string nodeId, string fromVersion, string toVersion)
    {
        var risk = ComputeBreakingChangeRisk(fromVersion, toVersion);
        return Task.FromResult(risk > 0.6);
    }

    private async Task<ApiSurfaceDiff?> CompareApiSurfaceAsync(DependencyNode? node, string targetVersion)
    {
        if (_apiSurface is null || node?.Ecosystem is null) return null;
        if (string.Equals(node.Version, targetVersion, StringComparison.OrdinalIgnoreCase)) return null;

        try
        {
            return await _apiSurface.CompareAsync(node.Ecosystem, node.Name, node.Version, targetVersion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "API comparison failed for {Package}; using version-based signals only", node.Name);
            return null;
        }
    }

    /// <summary>
    /// Turns a signature such as "M:static Ns.Type.Name(System.String):System.Int32" into text a reviewer can read.
    /// </summary>
    private static string Describe(string signature)
    {
        if (signature.Length < 3) return signature;

        var kind = signature[0];
        var body = signature[2..];

        switch (kind)
        {
            case 'T':
                return $"type {body[..Math.Max(0, body.LastIndexOf(':'))]}";
            case 'B':
            {
                var split = body.IndexOf(':');
                return $"base type of {(split > 0 ? body[..split] : body)}";
            }
            case 'I':
            {
                var split = body.IndexOf(':');
                return split > 0 ? $"{body[..split]} no longer implements {body[(split + 1)..]}" : body;
            }
            default:
            {
                if (body.StartsWith("static ", StringComparison.Ordinal)) body = body["static ".Length..];

                // Members: drop the trailing ":ReturnType" after the parameter list. Fields and events have no parameter list.
                var close = body.LastIndexOf(')');
                return close >= 0 ? body[..(close + 1)] : body;
            }
        }
    }

    private sealed record SecurityAssessment(
        double Risk,
        string? Notice = null,
        RiskLevel? MinimumLevel = null,
        string? SuggestedMinimumVersion = null,
        IReadOnlyList<string>? AdvisoryIds = null);

    private async Task<SecurityAssessment> ComputeSecurityRiskAsync(DependencyNode? node, string targetVersion)
    {
        if (_vulnerabilityService is null || node is null)
            return new SecurityAssessment(VulnerabilityScoring.NoKnownVulnerabilities); // No vulnerability service configured — baseline low

        try
        {
            var report = await _vulnerabilityService.QueryAsync(
                node.Name, targetVersion, node.Ecosystem ?? "NuGet");

            if (!report.DataAvailable)
            {
                return new SecurityAssessment(VulnerabilityScoring.DataUnavailable,
                    report.Notice ?? $"Vulnerability data unavailable for {node.Name}@{targetVersion}; security risk not assessed");
            }

            return new SecurityAssessment(
                VulnerabilityScoring.ComputeRisk(report),
                MinimumLevel: VulnerabilityScoring.MinimumRiskLevel(report),
                SuggestedMinimumVersion: VulnerabilityScoring.SuggestMinimumFixedVersion(report, targetVersion),
                AdvisoryIds: report.Vulnerabilities.Select(v => v.Id).ToList());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to query vulnerability data for {Node}, falling back to baseline", node.Id);
            return new SecurityAssessment(VulnerabilityScoring.DataUnavailable,
                $"Vulnerability lookup failed for {node.Name}@{targetVersion}; security risk not assessed");
        }
    }

    private static double ComputeBreakingChangeRisk(string? currentVersion, string targetVersion)
    {
        if (currentVersion is null) return 0.5;

        var currentParts = VersionComparison.ParseParts(currentVersion);
        var targetParts = VersionComparison.ParseParts(targetVersion);

        if (currentParts.Length == 0 || targetParts.Length == 0) return 0.5;

        // Major version bump = high breaking risk
        if (targetParts[0] > currentParts[0]) return 0.9;
        // Minor version bump = moderate risk
        if (targetParts.Length > 1 && currentParts.Length > 1 && targetParts[1] > currentParts[1]) return 0.3;
        // Patch = low risk
        return 0.1;
    }

    private static double ComputeStabilityRisk(DependencyNode? node)
    {
        // Unknown age adds nothing: a made-up constant would just be noise on every score
        if (node?.LastUpdated is null) return 0.0;
        var age = DateTimeOffset.UtcNow - node.LastUpdated.Value;
        return age.TotalDays switch
        {
            > 365 => 0.8, // Not updated in a year
            > 180 => 0.5,
            > 90 => 0.3,
            _ => 0.1
        };
    }

    private static double ComputeComplexityRisk(int dependentCount)
    {
        return dependentCount switch
        {
            > 50 => 0.9,
            > 20 => 0.6,
            > 10 => 0.4,
            > 5 => 0.2,
            > 0 => 0.1,
            _ => 0.0 // No known dependents: no evidence of complexity (the graph may simply have no edges)
        };
    }

    private static RiskLevel ClassifyRisk(double score) => score switch
    {
        >= 0.75 => RiskLevel.Critical,
        >= 0.5 => RiskLevel.High,
        >= 0.25 => RiskLevel.Medium,
        _ => RiskLevel.Low
    };
}
