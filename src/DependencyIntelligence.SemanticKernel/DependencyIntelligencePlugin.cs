using System.ComponentModel;
using DependencyIntelligence.Core;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.SemanticKernel;

namespace DependencyIntelligence.SemanticKernel;

/// <summary>
/// Semantic Kernel plugin exposing dependency intelligence capabilities as AI-callable functions.
/// Enables natural language interaction for dependency decisions, risk assessment, and rollout planning.
/// </summary>
public sealed class DependencyIntelligencePlugin
{
    private const string PackageIdDescription =
        "Package name (e.g., Newtonsoft.Json) or the exact ID from search_dependencies. Use the ID when the graph has several versions of the package.";

    private readonly IKnowledgeGraphService _graph;
    private readonly IRiskEngineService _riskEngine;
    private readonly IRolloutService _rollout;

    public DependencyIntelligencePlugin(
        IKnowledgeGraphService graph,
        IRiskEngineService riskEngine,
        IRolloutService rollout)
    {
        _graph = graph;
        _riskEngine = riskEngine;
        _rollout = rollout;
    }

    /// <summary>
    /// Appends the disclaimer so an LLM relaying the result also relays the caveat.
    /// </summary>
    private static string WithNotice(string text) => $"{text}\n\n---\n*{Disclaimer.Short}*";

    [KernelFunction("analyze_upgrade_risk")]
    [Description("Analyze the risk of upgrading a dependency to a target version. Returns risk score, blast radius, and safety recommendation.")]
    public async Task<string> AnalyzeUpgradeRiskAsync(
        [Description(PackageIdDescription)] string packageId,
        [Description("The target version to upgrade to")] string targetVersion)
    {
        var (node, error) = await _graph.FindPackageAsync(packageId);
        if (node is null) return WithNotice(error!);

        var risk = await _riskEngine.ComputeRiskAsync(node.Id, targetVersion);
        return WithNotice($"""
            ## Risk Analysis: {packageId} → {targetVersion}
            
            **Overall Risk:** {risk.Level} ({risk.OverallScore:P0})
            - Breaking Change Risk: {risk.BreakingChangeRisk:P0}
            - Security Risk: {risk.SecurityRisk:P0}
            - Stability Risk: {risk.StabilityRisk:P0}
            - Complexity Risk: {risk.ComplexityRisk:P0}
            - Blast Radius: {risk.BlastRadius:P0}
            
            **Risk Factors:**
            {string.Join("\n", risk.RiskFactors.Select(f => $"- {f}"))}
            
            **Assessment:** {(risk.Level <= RiskLevel.Medium ? "No elevated risk found by this tool (not a guarantee of safety)" : "⚠️ Elevated risk: plan the rollout carefully")}
            """);
    }

    [KernelFunction("get_impact_analysis")]
    [Description("Get full impact analysis for upgrading a dependency, including affected repos, teams, pipelines, and the aggregate risk.")]
    public async Task<string> GetImpactAnalysisAsync(
        [Description(PackageIdDescription)] string packageId,
        [Description("Current version")] string fromVersion,
        [Description("Target version")] string toVersion)
    {
        var (node, error) = await _graph.FindPackageAsync(packageId, fromVersion);
        if (node is null) return WithNotice(error!);

        var impact = await _riskEngine.AnalyzeImpactAsync(node.Id, fromVersion, toVersion);
        return WithNotice($"""
            ## Impact Analysis: {packageId} {fromVersion} → {toVersion}
            
            **Consumers:**
            - Direct: {impact.DirectConsumers}
            - Transitive: {impact.TransitiveConsumers}
            
            **Affected Repositories:** {impact.AffectedRepositories.Count}
            {string.Join("\n", impact.AffectedRepositories.Select(r => $"- {r}"))}
            
            **Affected Teams:** {string.Join(", ", impact.AffectedTeams)}
            
            **Pipelines:** {string.Join(", ", impact.AffectedPipelines)}
            
            **Aggregate Risk:** {impact.AggregateRisk?.Level} ({impact.AggregateRisk?.OverallScore:P0})
            """);
    }

    [KernelFunction("create_rollout_plan")]
    [Description("Create a risk-ordered rollout plan for upgrading a dependency across all affected repos. Selects a strategy from the upgrade's risk.")]
    public async Task<string> CreateRolloutPlanAsync(
        [Description(PackageIdDescription)] string packageId,
        [Description("Target version")] string targetVersion,
        [Description("Optional strategy: Sequential, Parallel, Canary, RiskBased")] string? strategy = null)
    {
        var (node, error) = await _graph.FindPackageAsync(packageId);
        if (node is null) return WithNotice(error!);

        RolloutStrategy? parsedStrategy = strategy is not null && Enum.TryParse<RolloutStrategy>(strategy, true, out var s) ? s : null;
        var plan = await _rollout.CreatePlanAsync(node.Id, targetVersion, parsedStrategy);

        var waveDetails = string.Join("\n", plan.Waves.Select(w =>
            $"  **Wave {w.Order}: {w.Name}** ({w.RepositoryIds.Count} repos)\n" +
            string.Join("\n", w.RepositoryIds.Select(r => $"    - {r}"))));

        return WithNotice($"""
            ## Rollout Plan Created
            
            **Plan ID:** {plan.Id}
            **Strategy:** {plan.Strategy}
            **Status:** {plan.Status}
            **Waves:** {plan.Waves.Count}
            
            ### Waves:
            {waveDetails}
            
            Use `advance_rollout` to begin execution.
            """);
    }

    [KernelFunction("advance_rollout")]
    [Description("Advance a rollout plan to the next wave after validation passes.")]
    public async Task<string> AdvanceRolloutAsync(
        [Description("The rollout plan ID")] string planId)
    {
        var plan = await _rollout.AdvanceWaveAsync(planId);
        var activeWave = plan.Waves.FirstOrDefault(w => w.Status == RolloutStatus.InProgress);
        return WithNotice($"""
            ## Rollout Advanced
            
            **Plan:** {plan.Id}
            **Status:** {plan.Status}
            **Active Wave:** {activeWave?.Name ?? "None (completed)"}
            **Repos in Progress:** {activeWave?.RepositoryIds.Count ?? 0}
            """);
    }

    [KernelFunction("detect_duplicates")]
    [Description("Detect duplicate or redundant dependencies across the organization to reduce storage costs.")]
    public async Task<string> DetectDuplicatesAsync(
        [Description("Optional organization filter")] string? organization = null)
    {
        var duplicates = await _graph.DetectDuplicatesAsync(organization);
        if (duplicates.Count == 0) return WithNotice("No duplicate dependencies detected.");

        var details = string.Join("\n", duplicates.Select(d =>
            $"- **{d.PackageName}**: {d.Versions.Count} versions ({string.Join(", ", d.Versions)}) across {d.AffectedRepositories.Count} repos. Recommend: {d.RecommendedVersion}"));

        return WithNotice($"""
            ## Duplicate Dependencies Detected
            
            **Total Duplicates:** {duplicates.Count}
            **Repositories involved:** {duplicates.SelectMany(d => d.AffectedRepositories).Distinct().Count()}
            
            ### Details:
            {details}
            
            Aligning each package on one version reduces the number of versions to test and patch.
            """);
    }

    [KernelFunction("analyze_complexity")]
    [Description("Analyze dependency chain complexity for a repository and get simplification recommendations.")]
    public async Task<string> AnalyzeComplexityAsync(
        [Description("The repository ID to analyze")] string repositoryId)
    {
        var analysis = await _graph.AnalyzeComplexityAsync(repositoryId);
        return WithNotice($"""
            ## Complexity Analysis: {repositoryId}
            
            **Metrics:**
            - Max Dependency Depth: {analysis.MaxDepth}
            - Total Nodes: {analysis.TotalNodes}
            - Total Edges: {analysis.TotalEdges}
            - Cyclomatic Complexity: {analysis.CyclomaticComplexity:F1}
            
            **High-Risk Chains:**
            {string.Join("\n", analysis.HighRiskChains.Select(c => $"- ⚠️ {c}"))}
            
            **Recommendations:**
            {string.Join("\n", analysis.SimplificationRecommendations.Select(r => $"- 💡 {r}"))}
            """);
    }

    [KernelFunction("search_dependencies")]
    [Description("Search the dependency knowledge graph for packages by name or ecosystem.")]
    public async Task<string> SearchDependenciesAsync(
        [Description("Search query (package name or partial match)")] string query,
        [Description("Optional ecosystem filter: NuGet, npm, Maven, etc.")] string? ecosystem = null)
    {
        var nodes = await _graph.SearchNodesAsync(query, ecosystem);
        if (nodes.Count == 0) return WithNotice($"No dependencies found matching '{query}'.");

        var results = string.Join("\n", nodes.Select(n =>
            $"- **{n.Name}** v{n.Version} ({n.Ecosystem}) | ID: {n.Id} | Owner: {n.Owner ?? "unknown"} | Consumers: {n.ConsumerCount}"));

        return WithNotice($"""
            ## Search Results for '{query}'
            
            Found {nodes.Count} matching dependencies:
            {results}
            """);
    }
}
