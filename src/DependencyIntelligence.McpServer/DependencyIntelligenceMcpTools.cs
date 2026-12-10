using System.Text.Json;
using DependencyIntelligence.Core;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.McpServer;

/// <summary>
/// MCP (Model Context Protocol) tool definitions for the Dependency Intelligence platform.
/// Exposes self-service dependency insights to AI agents and engineering assistants.
/// </summary>
public sealed class DependencyIntelligenceMcpTools
{
    private readonly IKnowledgeGraphService _graph;
    private readonly IRiskEngineService _riskEngine;
    private readonly IRolloutService _rollout;

    public DependencyIntelligenceMcpTools(
        IKnowledgeGraphService graph,
        IRiskEngineService riskEngine,
        IRolloutService rollout)
    {
        _graph = graph;
        _riskEngine = riskEngine;
        _rollout = rollout;
    }

    /// <summary>
    /// Returns the MCP tool manifest describing available tools.
    /// </summary>
    public static McpToolManifest GetManifest() => new()
    {
        Tools =
        [
            new McpToolDefinition
            {
                Name = "dependency_risk_check",
                Description = "Check the risk level of upgrading a dependency. Returns risk score, breaking change probability, and blast radius.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        packageId = new { type = "string", description = "Package identifier (e.g., Newtonsoft.Json, react)" },
                        targetVersion = new { type = "string", description = "Version to upgrade to" }
                    },
                    required = new[] { "packageId", "targetVersion" }
                }
            },
            new McpToolDefinition
            {
                Name = "dependency_impact",
                Description = "Analyze the full impact of a dependency change: affected repos, teams and pipelines, plus the risk score.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        packageId = new { type = "string", description = "Package identifier" },
                        fromVersion = new { type = "string", description = "Current version" },
                        toVersion = new { type = "string", description = "Target version" }
                    },
                    required = new[] { "packageId", "fromVersion", "toVersion" }
                }
            },
            new McpToolDefinition
            {
                Name = "dependency_search",
                Description = "Search the org-wide dependency knowledge graph for packages.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "Search term" },
                        ecosystem = new { type = "string", description = "Optional: NuGet, npm, Maven, pip" }
                    },
                    required = new[] { "query" }
                }
            },
            new McpToolDefinition
            {
                Name = "rollout_plan_create",
                Description = "Create a risk-ordered rollout plan for a dependency upgrade across affected repos.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        packageId = new { type = "string", description = "Package to upgrade" },
                        targetVersion = new { type = "string", description = "Target version" },
                        strategy = new { type = "string", description = "Optional: Sequential, Parallel, Canary, RiskBased" }
                    },
                    required = new[] { "packageId", "targetVersion" }
                }
            },
            new McpToolDefinition
            {
                Name = "rollout_status",
                Description = "Get the status of active rollout plans.",
                InputSchema = new
                {
                    type = "object",
                    properties = new { },
                    required = Array.Empty<string>()
                }
            },
            new McpToolDefinition
            {
                Name = "detect_duplicates",
                Description = "Find duplicate/redundant dependencies across the org with cost savings estimate.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        organization = new { type = "string", description = "Optional org filter" }
                    },
                    required = Array.Empty<string>()
                }
            },
            new McpToolDefinition
            {
                Name = "complexity_analysis",
                Description = "Analyze dependency chain complexity for a repository.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        repositoryId = new { type = "string", description = "Repository ID to analyze" }
                    },
                    required = new[] { "repositoryId" }
                }
            }
        ]
    };

    /// <summary>
    /// Execute an MCP tool invocation.
    /// </summary>
    public async Task<McpToolResult> ExecuteToolAsync(string toolName, JsonElement arguments)
    {
        return toolName switch
        {
            "dependency_risk_check" => await ExecuteRiskCheckAsync(arguments),
            "dependency_impact" => await ExecuteImpactAsync(arguments),
            "dependency_search" => await ExecuteSearchAsync(arguments),
            "rollout_plan_create" => await ExecuteRolloutCreateAsync(arguments),
            "rollout_status" => await ExecuteRolloutStatusAsync(),
            "detect_duplicates" => await ExecuteDuplicatesAsync(arguments),
            "complexity_analysis" => await ExecuteComplexityAsync(arguments),
            _ => new McpToolResult { IsError = true, Content = $"Unknown tool: {toolName}" }
        };
    }

    private async Task<McpToolResult> ExecuteRiskCheckAsync(JsonElement args)
    {
        var packageId = args.GetProperty("packageId").GetString()!;
        var targetVersion = args.GetProperty("targetVersion").GetString()!;
        var risk = await _riskEngine.ComputeRiskAsync(packageId, targetVersion);
        return new McpToolResult { Content = JsonSerializer.Serialize(risk) };
    }

    private async Task<McpToolResult> ExecuteImpactAsync(JsonElement args)
    {
        var packageId = args.GetProperty("packageId").GetString()!;
        var fromVersion = args.GetProperty("fromVersion").GetString()!;
        var toVersion = args.GetProperty("toVersion").GetString()!;
        var impact = await _riskEngine.AnalyzeImpactAsync(packageId, fromVersion, toVersion);
        return new McpToolResult { Content = JsonSerializer.Serialize(impact) };
    }

    private async Task<McpToolResult> ExecuteSearchAsync(JsonElement args)
    {
        var query = args.GetProperty("query").GetString()!;
        var ecosystem = args.TryGetProperty("ecosystem", out var eco) ? eco.GetString() : null;
        var results = await _graph.SearchNodesAsync(query, ecosystem);
        return new McpToolResult { Content = JsonSerializer.Serialize(results) };
    }

    private async Task<McpToolResult> ExecuteRolloutCreateAsync(JsonElement args)
    {
        var packageId = args.GetProperty("packageId").GetString()!;
        var targetVersion = args.GetProperty("targetVersion").GetString()!;
        RolloutStrategy? strategy = args.TryGetProperty("strategy", out var s)
            && Enum.TryParse<RolloutStrategy>(s.GetString(), true, out var parsed) ? parsed : null;
        var plan = await _rollout.CreatePlanAsync(packageId, targetVersion, strategy);
        return new McpToolResult { Content = JsonSerializer.Serialize(plan) };
    }

    private async Task<McpToolResult> ExecuteRolloutStatusAsync()
    {
        var plans = await _rollout.GetActivePlansAsync();
        return new McpToolResult { Content = JsonSerializer.Serialize(plans) };
    }

    private async Task<McpToolResult> ExecuteDuplicatesAsync(JsonElement args)
    {
        var org = args.TryGetProperty("organization", out var o) ? o.GetString() : null;
        var duplicates = await _graph.DetectDuplicatesAsync(org);
        return new McpToolResult { Content = JsonSerializer.Serialize(duplicates) };
    }

    private async Task<McpToolResult> ExecuteComplexityAsync(JsonElement args)
    {
        var repoId = args.GetProperty("repositoryId").GetString()!;
        var analysis = await _graph.AnalyzeComplexityAsync(repoId);
        return new McpToolResult { Content = JsonSerializer.Serialize(analysis) };
    }
}

/// <summary>MCP tool manifest.</summary>
public sealed class McpToolManifest
{
    public List<McpToolDefinition> Tools { get; init; } = [];
}

/// <summary>MCP tool definition conforming to the Model Context Protocol spec.</summary>
public sealed class McpToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required object InputSchema { get; init; }
}

/// <summary>MCP tool execution result.</summary>
public sealed class McpToolResult
{
    public string Content { get; init; } = string.Empty;
    public bool IsError { get; init; }

    /// <summary>
    /// Included in every result so an agent relaying the output also relays the caveat.
    /// </summary>
    public string Notice { get; init; } = Disclaimer.Short;
}
