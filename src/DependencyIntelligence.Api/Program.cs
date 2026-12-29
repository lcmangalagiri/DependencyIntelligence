using System.Text.Json;
using System.Text.Json.Serialization;
using DependencyIntelligence.Api;
using DependencyIntelligence.Core;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.McpServer;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.RiskEngine.ApiSurface;
using DependencyIntelligence.Rollout;
using DependencyIntelligence.SemanticKernel;
using Microsoft.OpenApi;
using Microsoft.SemanticKernel;

var builder = WebApplication.CreateBuilder(args);

// Core services
builder.Services.AddSingleton<KnowledgeGraphService>();
builder.Services.AddSingleton<IKnowledgeGraphService>(sp => sp.GetRequiredService<KnowledgeGraphService>());
builder.Services.AddHttpClient<IVulnerabilityService, OsvVulnerabilityService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence/1.0");
});
builder.Services.AddSingleton<IRiskHistoryStore, InMemoryRiskHistoryStore>();
builder.Services.AddSingleton(
    builder.Configuration.GetSection("DependencyIntelligence:RiskEngine").Get<RiskEngineOptions>() ?? new RiskEngineOptions());

// Public API comparison downloads packages from nuget.org and Maven Central; turn it off for hosts without that access
if (builder.Configuration.GetValue("DependencyIntelligence:ApiDiffEnabled", true))
{
    builder.Services.AddHttpClient<NuGetApiSurfaceComparer>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence/1.0");
    });
    builder.Services.AddHttpClient<MavenApiSurfaceComparer>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence/1.0");
    });
    builder.Services.AddSingleton<IApiSurfaceComparer>(sp => new CachedApiSurfaceComparer(() =>
        new CompositeApiSurfaceComparer(
            sp.GetRequiredService<NuGetApiSurfaceComparer>(),
            sp.GetRequiredService<MavenApiSurfaceComparer>())));
}

builder.Services.AddSingleton<IRiskEngineService>(sp =>
    new RiskEngineService(
        sp.GetRequiredService<IKnowledgeGraphService>(),
        sp.GetRequiredService<IVulnerabilityService>(),
        sp.GetRequiredService<ILogger<RiskEngineService>>(),
        sp.GetRequiredService<IRiskHistoryStore>(),
        sp.GetRequiredService<RiskEngineOptions>(),
        sp.GetService<IApiSurfaceComparer>()));
builder.Services.AddSingleton<IRolloutService, RolloutService>();

// Graph persistence: snapshot is loaded at startup and saved periodically and on shutdown
var graphStoragePath = builder.Configuration["DependencyIntelligence:GraphStoragePath"];
if (!string.IsNullOrWhiteSpace(graphStoragePath))
    builder.Services.AddHostedService<GraphSnapshotSaver>();

// MCP tools and server
builder.Services.AddDependencyIntelligenceMcp();

// Semantic Kernel
builder.Services.AddSingleton<DependencyIntelligencePlugin>();
builder.Services.AddSingleton(sp =>
{
    var kernelBuilder = Kernel.CreateBuilder();
    var plugin = sp.GetRequiredService<DependencyIntelligencePlugin>();
    kernelBuilder.Plugins.AddFromObject(plugin, "DependencyIntelligence");
    return kernelBuilder.Build();
});

// Enum names in requests and responses ("RiskBased", "High"); numbers are still accepted in requests
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Dependency Intelligence API",
        Version = "v1",
        Description = Disclaimer.Long,
        License = new OpenApiLicense
        {
            Name = "Apache-2.0",
            Url = new Uri("https://www.apache.org/licenses/LICENSE-2.0")
        }
    }));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Restore the persisted graph first so demo data never overwrites real data
var graphService = app.Services.GetRequiredService<KnowledgeGraphService>();
if (!string.IsNullOrWhiteSpace(graphStoragePath)
    && await JsonGraphSnapshotStore.LoadAsync(graphStoragePath) is { } persisted)
{
    graphService.ImportSnapshot(persisted);
}

// Demo data is opt-in (DependencyIntelligence:SeedDemoData) and only applied to an empty graph
if (app.Configuration.GetValue<bool>("DependencyIntelligence:SeedDemoData") && graphService.NodeCount == 0)
{
    await SeedDemoDataAsync(app.Services);
}

app.UseMcpOriginCheck(app.Configuration.GetSection("DependencyIntelligence:McpAllowedOrigins").Get<string[]>() ?? []);
app.UseHttpsRedirection();

// IDs such as npm:@types/node@18.0.0 contain a slash, which clients send as %2F; it is the one escape routing does not decode
app.Use((context, next) =>
{
    var values = context.Request.RouteValues;
    foreach (var (key, value) in values.ToList())
    {
        if (value is string text && text.Contains("%2F", StringComparison.OrdinalIgnoreCase))
            values[key] = text.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
    }
    return next(context);
});

// ═══════════════════════════════════════════════════════════
// Knowledge Graph APIs
// ═══════════════════════════════════════════════════════════

app.MapGet("/api/graph/nodes/{nodeId}", async (string nodeId, IKnowledgeGraphService graph) =>
    await graph.GetNodeAsync(nodeId) is { } node ? Results.Ok(node) : Results.NotFound())
    .WithName("GetNode").WithTags("KnowledgeGraph");

app.MapGet("/api/graph/search", async (string query, string? ecosystem, IKnowledgeGraphService graph) =>
    Results.Ok(await graph.SearchNodesAsync(query, ecosystem)))
    .WithName("SearchNodes").WithTags("KnowledgeGraph");

app.MapGet("/api/graph/nodes/{nodeId}/dependencies", async (string nodeId, bool? includeTransitive, IKnowledgeGraphService graph) =>
    Results.Ok(await graph.GetDependenciesAsync(nodeId, includeTransitive ?? false)))
    .WithName("GetDependencies").WithTags("KnowledgeGraph");

app.MapGet("/api/graph/nodes/{nodeId}/dependents", async (string nodeId, bool? includeTransitive, IKnowledgeGraphService graph) =>
    Results.Ok(await graph.GetDependentsAsync(nodeId, includeTransitive ?? false)))
    .WithName("GetDependents").WithTags("KnowledgeGraph");

app.MapGet("/api/graph/nodes/{nodeId}/transitive", async (string nodeId, int? maxDepth, IKnowledgeGraphService graph) =>
    Results.Ok(await graph.GetTransitiveClosureAsync(nodeId, maxDepth ?? 10)))
    .WithName("GetTransitiveClosure").WithTags("KnowledgeGraph");

app.MapGet("/api/graph/nodes/{nodeId}/affected-repos", async (string nodeId, IKnowledgeGraphService graph) =>
    Results.Ok(await graph.GetAffectedRepositoriesAsync(nodeId)))
    .WithName("GetAffectedRepos").WithTags("KnowledgeGraph");

app.MapGet("/api/graph/duplicates", async (string? organization, IKnowledgeGraphService graph) =>
    Results.Ok(await graph.DetectDuplicatesAsync(organization)))
    .WithName("DetectDuplicates").WithTags("KnowledgeGraph", "CostIntelligence");

app.MapGet("/api/graph/complexity/{repositoryId}", async (string repositoryId, IKnowledgeGraphService graph) =>
    Results.Ok(await graph.AnalyzeComplexityAsync(repositoryId)))
    .WithName("AnalyzeComplexity").WithTags("KnowledgeGraph", "Complexity");

app.MapPost("/api/graph/ingest", async (IngestRequest request, IKnowledgeGraphService graph) =>
{
    foreach (var node in request.Nodes ?? [])
        await graph.AddNodeAsync(node);
    await graph.IngestRepositoryAsync(request.Repository, request.Edges ?? []);

    // Packages without a node are linked to the repository but cannot be searched or scored, so tell the caller
    var unknown = new List<string>();
    foreach (var nodeId in request.Repository.DependencyNodeIds)
    {
        if (await graph.GetNodeAsync(nodeId) is null) unknown.Add(nodeId);
    }
    return Results.Accepted(value: new { PackagesWithoutDetails = unknown });
}).WithName("IngestRepository").WithTags("KnowledgeGraph");

// Same format the PR agent loads with --graph-snapshot, for org-wide blast radius in CI
app.MapGet("/api/graph/snapshot", (KnowledgeGraphService graph) =>
    Results.Ok(graph.ExportSnapshot()))
    .WithName("ExportGraphSnapshot").WithTags("KnowledgeGraph");

// ═══════════════════════════════════════════════════════════
// Risk Engine APIs
// ═══════════════════════════════════════════════════════════

app.MapGet("/api/risk/{nodeId}", async (string nodeId, string targetVersion, IKnowledgeGraphService graph, IRiskEngineService risk) =>
    await ForPackageAsync(graph, nodeId, null, async id => Results.Ok(await risk.ComputeRiskAsync(id, targetVersion))))
    .WithName("ComputeRisk").WithTags("RiskEngine");

app.MapGet("/api/risk/{nodeId}/history", async (string nodeId, int? count, IKnowledgeGraphService graph, IRiskEngineService risk) =>
    await ForPackageAsync(graph, nodeId, null, async id => Results.Ok(await risk.GetHistoricalRiskAsync(id, count ?? 10))))
    .WithName("GetRiskHistory").WithTags("RiskEngine");

app.MapGet("/api/risk/{nodeId}/impact", async (string nodeId, string fromVersion, string toVersion, IKnowledgeGraphService graph, IRiskEngineService risk) =>
    await ForPackageAsync(graph, nodeId, fromVersion, async id => Results.Ok(await risk.AnalyzeImpactAsync(id, fromVersion, toVersion))))
    .WithName("AnalyzeImpact").WithTags("RiskEngine");

app.MapGet("/api/risk/{nodeId}/breaking-change", async (string nodeId, string fromVersion, string toVersion, IRiskEngineService risk) =>
    Results.Ok(new { IsBreaking = await risk.PredictBreakingChangeAsync(nodeId, fromVersion, toVersion) }))
    .WithName("PredictBreakingChange").WithTags("RiskEngine");

// ═══════════════════════════════════════════════════════════
// Rollout Planning APIs
// ═══════════════════════════════════════════════════════════

app.MapPost("/api/rollout/plans", async (CreateRolloutRequest request, IKnowledgeGraphService graph, IRolloutService rollout) =>
    await ForPackageAsync(graph, request.NodeId, null, async id =>
    {
        var plan = await rollout.CreatePlanAsync(id, request.TargetVersion, request.Strategy);
        return Results.Created($"/api/rollout/plans/{Uri.EscapeDataString(plan.Id)}", plan);
    }))
    .WithName("CreateRolloutPlan").WithTags("Rollout");

app.MapGet("/api/rollout/plans/{planId}", async (string planId, IRolloutService rollout) =>
    await rollout.GetPlanAsync(planId) is { } plan ? Results.Ok(plan) : Results.NotFound())
    .WithName("GetRolloutPlan").WithTags("Rollout");

app.MapGet("/api/rollout/plans/active", async (IRolloutService rollout) =>
    Results.Ok(await rollout.GetActivePlansAsync()))
    .WithName("GetActivePlans").WithTags("Rollout");

app.MapPost("/api/rollout/plans/{planId}/advance", async (string planId, IRolloutService rollout) =>
    Results.Ok(await rollout.AdvanceWaveAsync(planId)))
    .WithName("AdvanceWave").WithTags("Rollout");

app.MapPost("/api/rollout/plans/{planId}/rollback", async (string planId, RollbackRequest request, IRolloutService rollout) =>
    Results.Ok(await rollout.RollbackWaveAsync(planId, request.Reason)))
    .WithName("RollbackWave").WithTags("Rollout");

app.MapPost("/api/rollout/plans/{planId}/waves/{waveOrder:int}/validate", async (string planId, int waveOrder, IRolloutService rollout) =>
    Results.Ok(await rollout.ValidateWaveAsync(planId, waveOrder)))
    .WithName("ValidateWave").WithTags("Rollout");

// ═══════════════════════════════════════════════════════════
// MCP Protocol Endpoints
// ═══════════════════════════════════════════════════════════

// Streamable HTTP transport for standard MCP clients
app.MapMcp("/mcp");

// The same tools as plain HTTP, for scripts and clients that do not speak MCP
app.MapGet("/mcp/tools", () => Results.Ok(DependencyIntelligenceMcpTools.GetManifest()))
    .WithName("ListMcpTools").WithTags("MCP");

app.MapPost("/mcp/tools/{toolName}/execute", async (string toolName, JsonElement arguments, DependencyIntelligenceMcpTools mcp) =>
{
    var result = await mcp.ExecuteToolAsync(toolName, arguments);
    return result.IsError ? Results.BadRequest(result) : Results.Ok(result);
}).WithName("ExecuteMcpTool").WithTags("MCP");

// ═══════════════════════════════════════════════════════════
// Health & Metadata
// ═══════════════════════════════════════════════════════════

app.MapGet("/health", () => Results.Ok(new
{
    Status = "Healthy",
    Service = "DependencyIntelligence",
    Version = "1.0.0",
    Timestamp = DateTimeOffset.UtcNow
})).WithName("HealthCheck");

app.Run();

// Accepts a node ID or a package name; an unknown or ambiguous package is a 404 that explains which IDs to use
static async Task<IResult> ForPackageAsync(
    IKnowledgeGraphService graph, string package, string? currentVersion, Func<string, Task<IResult>> action)
{
    var (node, error) = await graph.FindPackageAsync(package, currentVersion);
    return node is null ? Results.Problem(error, statusCode: StatusCodes.Status404NotFound) : await action(node.Id);
}

// ═══════════════════════════════════════════════════════════
// ═══════════════════════════════════════════════════════════
// Demo Data Seeder
// ═══════════════════════════════════════════════════════════

static async Task SeedDemoDataAsync(IServiceProvider services)
{
    var graph = services.GetRequiredService<IKnowledgeGraphService>();

    // Seed representative dependency nodes for demo
    var nodes = new[]
    {
        new DependencyNode { Id = "nuget-newtonsoft-json", Name = "Newtonsoft.Json", Version = "13.0.3", Ecosystem = "NuGet", Owner = "team-platform", Team = "Platform", ConsumerCount = 42, LastUpdated = DateTimeOffset.UtcNow.AddDays(-90) },
        new DependencyNode { Id = "nuget-system-text-json", Name = "System.Text.Json", Version = "8.0.0", Ecosystem = "NuGet", Owner = "team-backend", Team = "Backend", ConsumerCount = 28, LastUpdated = DateTimeOffset.UtcNow.AddDays(-30) },
        new DependencyNode { Id = "nuget-azure-identity", Name = "Azure.Identity", Version = "1.10.4", Ecosystem = "NuGet", Owner = "team-infrastructure", Team = "Infrastructure", ConsumerCount = 15, LastUpdated = DateTimeOffset.UtcNow.AddDays(-14) },
        new DependencyNode { Id = "nuget-moq", Name = "Moq", Version = "4.20.70", Ecosystem = "NuGet", Owner = "team-platform", Team = "Platform", ConsumerCount = 35, LastUpdated = DateTimeOffset.UtcNow.AddDays(-180) },
        new DependencyNode { Id = "nuget-serilog", Name = "Serilog", Version = "3.1.1", Ecosystem = "NuGet", Owner = "team-backend", Team = "Backend", ConsumerCount = 22, LastUpdated = DateTimeOffset.UtcNow.AddDays(-60) },
        new DependencyNode { Id = "npm-react", Name = "react", Version = "18.2.0", Ecosystem = "npm", Owner = "team-frontend", Team = "Frontend", ConsumerCount = 12, LastUpdated = DateTimeOffset.UtcNow.AddDays(-45) },
        new DependencyNode { Id = "nuget-ef-core", Name = "Microsoft.EntityFrameworkCore", Version = "8.0.1", Ecosystem = "NuGet", Owner = "team-backend", Team = "Platform", ConsumerCount = 18, LastUpdated = DateTimeOffset.UtcNow.AddDays(-20) },
    };

    foreach (var node in nodes)
        await graph.AddNodeAsync(node);

    // Seed edges (dependency relationships)
    var edges = new[]
    {
        new DependencyEdge { Id = "edge-1", SourceNodeId = "nuget-ef-core", TargetNodeId = "nuget-system-text-json", Type = DependencyType.Direct },
        new DependencyEdge { Id = "edge-2", SourceNodeId = "nuget-azure-identity", TargetNodeId = "nuget-system-text-json", Type = DependencyType.Transitive, IsTransitive = true, Depth = 2 },
        new DependencyEdge { Id = "edge-3", SourceNodeId = "nuget-serilog", TargetNodeId = "nuget-newtonsoft-json", Type = DependencyType.Direct },
    };

    foreach (var edge in edges)
        await graph.AddEdgeAsync(edge);

    // Seed repositories
    var repos = new[]
    {
        new RepositoryInfo { Id = "repo-platform-core", Name = "Platform.Core", Team = "Platform", Organization = "ExampleOrg", BuildPipeline = "platform-ci", DependencyNodeIds = ["nuget-newtonsoft-json", "nuget-ef-core", "nuget-moq"], LastScanned = DateTimeOffset.UtcNow },
        new RepositoryInfo { Id = "repo-backend-api", Name = "Backend.Api", Team = "Backend", Organization = "ExampleOrg", BuildPipeline = "backend-ci", DependencyNodeIds = ["nuget-system-text-json", "nuget-serilog", "nuget-azure-identity"], LastScanned = DateTimeOffset.UtcNow },
        new RepositoryInfo { Id = "repo-frontend-app", Name = "Frontend.App", Team = "Frontend", Organization = "ExampleOrg", BuildPipeline = "frontend-ci", DependencyNodeIds = ["nuget-azure-identity", "npm-react", "nuget-newtonsoft-json"], LastScanned = DateTimeOffset.UtcNow },
    };

    foreach (var repo in repos)
        await graph.IngestRepositoryAsync(repo, []);
}

// ═══════════════════════════════════════════════════════════
// Request/Response DTOs
// ═══════════════════════════════════════════════════════════

record IngestRequest(RepositoryInfo Repository, List<DependencyEdge>? Edges, List<DependencyNode>? Nodes);
record CreateRolloutRequest(string NodeId, string TargetVersion, RolloutStrategy? Strategy);
record RollbackRequest(string Reason);
