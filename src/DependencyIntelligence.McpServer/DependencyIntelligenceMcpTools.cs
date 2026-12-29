using System.Text.Json;
using System.Text.Json.Serialization;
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
    private const string PackageIdDescription =
        "Package name (e.g., Newtonsoft.Json, react) or the exact Id from dependency_search. Use the Id when the graph has several versions of the package.";

    // Enum names instead of numbers: an agent cannot know that Level 2 means High
    private static readonly JsonSerializerOptions ResultJson = new() { Converters = { new JsonStringEnumConverter() } };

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
                Description = "Check the risk of upgrading a dependency and why. Returns OverallScore (0 to 1) and Level (Low, Medium, High, Critical) "
                    + "with the reasoning: RiskFactors in plain language, the component risks and the Weights that combine them, security AdvisoryIds, "
                    + "SuggestedMinimumVersion, and ApiBreaking (whether public API was removed or changed; null when it could not be compared).",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        packageId = new { type = "string", description = PackageIdDescription },
                        targetVersion = new { type = "string", description = "Version to upgrade to" }
                    },
                    required = new[] { "packageId", "targetVersion" }
                }
            },
            new McpToolDefinition
            {
                Name = "dependency_risk_history",
                Description = "Get earlier risk scores for a dependency, newest first, each with its reasoning. Shows how the risk changed over time; does not compute a new score.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        packageId = new { type = "string", description = PackageIdDescription },
                        count = new { type = "integer", description = "Optional: maximum number of scores to return (default 10)" }
                    },
                    required = new[] { "packageId" }
                }
            },
            new McpToolDefinition
            {
                Name = "dependency_impact",
                Description = "Analyze the full impact of a dependency change: affected repos, teams and pipelines, plus the risk score and its reasoning (AggregateRisk).",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        packageId = new { type = "string", description = PackageIdDescription },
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
                ReadOnly = false,
                Description = "Create a risk-ordered rollout plan for a dependency upgrade across affected repos.",
                InputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        packageId = new { type = "string", description = PackageIdDescription },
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
        if (FindArgumentProblem(toolName, arguments) is { } problem)
            return new McpToolResult { IsError = true, Content = problem };

        return toolName switch
        {
            "dependency_risk_check" => await ExecuteRiskCheckAsync(arguments),
            "dependency_risk_history" => await ExecuteRiskHistoryAsync(arguments),
            "dependency_impact" => await ExecuteImpactAsync(arguments),
            "dependency_search" => await ExecuteSearchAsync(arguments),
            "rollout_plan_create" => await ExecuteRolloutCreateAsync(arguments),
            "rollout_status" => await ExecuteRolloutStatusAsync(),
            "detect_duplicates" => await ExecuteDuplicatesAsync(arguments),
            "complexity_analysis" => await ExecuteComplexityAsync(arguments),
            _ => new McpToolResult { IsError = true, Content = $"Unknown tool: {toolName}" }
        };
    }

    // Agents get arguments wrong; say which one so they can correct the call
    private static string? FindArgumentProblem(string toolName, JsonElement arguments)
    {
        if (GetManifest().Tools.Find(t => t.Name == toolName) is not { } tool) return null; // reported as an unknown tool
        if (arguments.ValueKind != JsonValueKind.Object) return "Arguments must be a JSON object.";

        var schema = JsonSerializer.SerializeToElement(tool.InputSchema);
        foreach (var name in schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()!))
        {
            if (!arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                return $"Argument '{name}' is required.";
        }
        foreach (var property in schema.GetProperty("properties").EnumerateObject())
        {
            if (property.Value.GetProperty("type").GetString() == "string"
                && arguments.TryGetProperty(property.Name, out var value)
                && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                return $"Argument '{property.Name}' must be a string.";
        }
        return null;
    }

    private async Task<McpToolResult> ExecuteRiskCheckAsync(JsonElement args)
    {
        var packageId = args.GetProperty("packageId").GetString()!;
        var targetVersion = args.GetProperty("targetVersion").GetString()!;
        var (node, error) = await ResolvePackageAsync(packageId);
        if (node is null) return error!;

        var risk = await _riskEngine.ComputeRiskAsync(node.Id, targetVersion);
        return Success(risk);
    }

    private async Task<McpToolResult> ExecuteRiskHistoryAsync(JsonElement args)
    {
        var packageId = args.GetProperty("packageId").GetString()!;
        var count = args.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : 10;
        var (node, error) = await ResolvePackageAsync(packageId);
        if (node is null) return error!;

        var history = await _riskEngine.GetHistoricalRiskAsync(node.Id, count);
        return Success(history);
    }

    private async Task<McpToolResult> ExecuteImpactAsync(JsonElement args)
    {
        var packageId = args.GetProperty("packageId").GetString()!;
        var fromVersion = args.GetProperty("fromVersion").GetString()!;
        var toVersion = args.GetProperty("toVersion").GetString()!;
        var (node, error) = await ResolvePackageAsync(packageId, fromVersion);
        if (node is null) return error!;

        var impact = await _riskEngine.AnalyzeImpactAsync(node.Id, fromVersion, toVersion);
        return Success(impact);
    }

    private async Task<McpToolResult> ExecuteSearchAsync(JsonElement args)
    {
        var query = args.GetProperty("query").GetString()!;
        var ecosystem = args.TryGetProperty("ecosystem", out var eco) ? eco.GetString() : null;
        var results = await _graph.SearchNodesAsync(query, ecosystem);
        return Success(results);
    }

    private async Task<McpToolResult> ExecuteRolloutCreateAsync(JsonElement args)
    {
        var packageId = args.GetProperty("packageId").GetString()!;
        var targetVersion = args.GetProperty("targetVersion").GetString()!;
        RolloutStrategy? strategy = args.TryGetProperty("strategy", out var s)
            && Enum.TryParse<RolloutStrategy>(s.GetString(), true, out var parsed) ? parsed : null;
        var (node, error) = await ResolvePackageAsync(packageId);
        if (node is null) return error!;

        var plan = await _rollout.CreatePlanAsync(node.Id, targetVersion, strategy);
        return Success(plan);
    }

    private async Task<McpToolResult> ExecuteRolloutStatusAsync()
    {
        var plans = await _rollout.GetActivePlansAsync();
        return Success(plans);
    }

    private async Task<McpToolResult> ExecuteDuplicatesAsync(JsonElement args)
    {
        var org = args.TryGetProperty("organization", out var o) ? o.GetString() : null;
        var duplicates = await _graph.DetectDuplicatesAsync(org);
        return Success(duplicates);
    }

    private async Task<McpToolResult> ExecuteComplexityAsync(JsonElement args)
    {
        var repoId = args.GetProperty("repositoryId").GetString()!;
        var analysis = await _graph.AnalyzeComplexityAsync(repoId);
        return Success(analysis);
    }

    private async Task<(DependencyNode? Node, McpToolResult? Error)> ResolvePackageAsync(string packageId, string? currentVersion = null)
    {
        var (node, error) = await _graph.FindPackageAsync(packageId, currentVersion);
        return (node, node is null ? new McpToolResult { IsError = true, Content = error! } : null);
    }

    private static McpToolResult Success<T>(T value) => new() { Content = JsonSerializer.Serialize(value, ResultJson) };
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

    /// <summary>False when the tool stores something. MCP clients may ask the user before calling it.</summary>
    public bool ReadOnly { get; init; } = true;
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
