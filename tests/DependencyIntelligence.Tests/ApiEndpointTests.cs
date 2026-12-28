using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DependencyIntelligence.Api;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine.ApiSurface;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DependencyIntelligence.Tests;

/// <summary>
/// Runs the real API in memory. Vulnerability lookups are stubbed, and package downloads and graph files are off.
/// </summary>
public sealed class ApiEndpointTests : IDisposable
{
    private const string TypesNode = "npm:@types/node@18.0.0";
    private const string TypesNodeInUrl = "npm:@types%2Fnode@18.0.0";

    private readonly WebApplicationFactory<GraphSnapshotSaver> _factory;
    private readonly HttpClient _client;

    public ApiEndpointTests()
    {
        _factory = CreateApi();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static WebApplicationFactory<GraphSnapshotSaver> CreateApi(bool apiDiff = false)
        => new WebApplicationFactory<GraphSnapshotSaver>().WithWebHostBuilder(builder => builder
            .UseSetting("DependencyIntelligence:GraphStoragePath", "")
            .UseSetting("DependencyIntelligence:SeedDemoData", "false")
            .UseSetting("DependencyIntelligence:ApiDiffEnabled", apiDiff.ToString())
            .ConfigureTestServices(services => services.AddSingleton<IVulnerabilityService, NoVulnerabilities>()));

    private sealed class NoVulnerabilities : IVulnerabilityService
    {
        public Task<VulnerabilityReport> QueryAsync(string packageName, string version, string ecosystem)
            => Task.FromResult(new VulnerabilityReport { PackageName = packageName, Version = version, Ecosystem = ecosystem });
    }

    private static object Package(string id, string name, string version, string ecosystem = "NuGet") => new { id, name, version, ecosystem };

    private async Task<JsonElement> IngestAsync(string[] dependencyNodeIds, params object[] nodes)
    {
        var repository = new { id = "repo-web", name = "Web", team = "Frontend", buildPipeline = "web-ci", dependencyNodeIds };
        var response = await _client.PostAsJsonAsync("/api/graph/ingest", new { repository, nodes });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<JsonElement> IngestSerilogAsync()
        => IngestAsync(["nuget:serilog@3.1.1"], Package("nuget:serilog@3.1.1", "Serilog", "3.1.1"));

    private static async Task<string> DetailOfNotFoundAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()!;
    }

    // ── finding the package ─────────────────────────────────

    [Theory]
    [InlineData("Serilog")]
    [InlineData("nuget:serilog@3.1.1")]
    public async Task Risk_AcceptsNameOrId_AndExplainsTheScore(string package)
    {
        await IngestSerilogAsync();

        var risk = await _client.GetFromJsonAsync<JsonElement>($"/api/risk/{package}?targetVersion=4.0.0");

        risk.GetProperty("targetNodeId").GetString().Should().Be("nuget:serilog@3.1.1");
        risk.GetProperty("level").GetString().Should().BeOneOf(Enum.GetNames<RiskLevel>());
        risk.GetProperty("riskFactors").EnumerateArray().Select(f => f.GetString()).Should().Contain("Major version bump detected");
        risk.GetProperty("weights").GetProperty("blastRadius").GetDouble().Should().BeGreaterThan(0);
        risk.GetProperty("blastRadius").GetDouble().Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData("/api/risk/Left.Pad?targetVersion=2.0.0")]
    [InlineData("/api/risk/Left.Pad/history")]
    [InlineData("/api/risk/Left.Pad/impact?fromVersion=1.0.0&toVersion=2.0.0")]
    public async Task UnknownPackage_Is404InsteadOfALowScore(string url)
    {
        (await DetailOfNotFoundAsync(await _client.GetAsync(url))).Should().Contain("not in the knowledge graph");
    }

    [Fact]
    public async Task NameWithSeveralVersions_Is404ThatListsTheIds()
    {
        await IngestAsync(["nuget:serilog@3.1.1"],
            Package("nuget:serilog@3.1.1", "Serilog", "3.1.1"), Package("nuget:serilog@4.0.0", "Serilog", "4.0.0"));

        var detail = await DetailOfNotFoundAsync(await _client.GetAsync("/api/risk/Serilog?targetVersion=4.1.0"));

        detail.Should().Contain("nuget:serilog@3.1.1").And.Contain("nuget:serilog@4.0.0");
    }

    [Fact]
    public async Task Impact_UsesFromVersionToPickTheEntry_AndListsWhoIsAffected()
    {
        await IngestAsync(["nuget:serilog@3.1.1"],
            Package("nuget:serilog@3.1.1", "Serilog", "3.1.1"), Package("nuget:serilog@4.0.0", "Serilog", "4.0.0"));

        var impact = await _client.GetFromJsonAsync<JsonElement>("/api/risk/Serilog/impact?fromVersion=3.1.1&toVersion=4.1.0");

        impact.GetProperty("dependencyNodeId").GetString().Should().Be("nuget:serilog@3.1.1");
        impact.GetProperty("affectedRepositories")[0].GetString().Should().Be("Web");
        impact.GetProperty("affectedTeams")[0].GetString().Should().Be("Frontend");
        impact.GetProperty("affectedPipelines")[0].GetString().Should().Be("web-ci");
    }

    [Theory]
    [InlineData("/api/graph/nodes/" + TypesNodeInUrl)]
    [InlineData("/api/graph/nodes/" + TypesNodeInUrl + "/affected-repos")]
    [InlineData("/api/risk/" + TypesNodeInUrl + "?targetVersion=20.0.0")]
    [InlineData("/api/risk/@types%2Fnode?targetVersion=20.0.0")]
    public async Task ScopedNpmPackages_WorkInUrls(string url)
    {
        await IngestAsync([TypesNode], Package(TypesNode, "@types/node", "18.0.0", "npm"));

        var response = await _client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain(TypesNode);
    }

    // ── ingest and export ───────────────────────────────────

    [Fact]
    public async Task Ingest_ReportsPackagesWithoutDetails()
    {
        var result = await IngestAsync(["nuget:serilog@3.1.1", "nuget:ghost@1.0.0"], Package("nuget:serilog@3.1.1", "Serilog", "3.1.1"));

        result.GetProperty("packagesWithoutDetails").EnumerateArray().Select(id => id.GetString()).Should().Equal("nuget:ghost@1.0.0");
    }

    [Fact]
    public async Task Ingest_StillAcceptsRequestsWithoutNodes()
    {
        var repository = new { id = "repo-web", name = "Web", dependencyNodeIds = new[] { "nuget:serilog@3.1.1" } };

        var response = await _client.PostAsJsonAsync("/api/graph/ingest", new { repository, edges = Array.Empty<object>() });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var repos = await _client.GetFromJsonAsync<JsonElement>("/api/graph/nodes/nuget:serilog@3.1.1/affected-repos");
        repos.GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task ExportedSnapshot_CanBeLoadedByThePrAgent()
    {
        await IngestSerilogAsync();
        var path = Path.Combine(Path.GetTempPath(), "depintel-" + Guid.NewGuid().ToString("N") + ".json");

        try
        {
            await File.WriteAllTextAsync(path, await _client.GetStringAsync("/api/graph/snapshot"));
            var loaded = await JsonGraphSnapshotStore.LoadAsync(path);

            loaded!.Nodes.Should().ContainSingle(n => n.Id == "nuget:serilog@3.1.1");
            loaded.Repositories.Should().ContainSingle(r => r.Id == "repo-web");
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ── rollout plans ───────────────────────────────────────

    [Theory]
    [InlineData("\"RiskBased\"")]
    [InlineData("3")]
    public async Task CreatePlan_AcceptsStrategyNameOrNumber_AndLocationLeadsToThePlan(string strategy)
    {
        await IngestSerilogAsync();
        using var body = new StringContent(
            $$"""{"nodeId":"Serilog","targetVersion":"4.0.0","strategy":{{strategy}}}""", Encoding.UTF8, "application/json");

        var created = await _client.PostAsync("/api/rollout/plans", body);

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var plan = await _client.GetFromJsonAsync<JsonElement>(created.Headers.Location);
        plan.GetProperty("id").GetString().Should().Be(id);
        plan.GetProperty("strategy").GetString().Should().Be("RiskBased");
    }

    [Fact]
    public async Task CreatePlan_LocationWorksForScopedNpmPackages()
    {
        await IngestAsync([TypesNode], Package(TypesNode, "@types/node", "18.0.0", "npm"));

        var created = await _client.PostAsJsonAsync("/api/rollout/plans", new { nodeId = TypesNode, targetVersion = "20.0.0" });

        (await _client.GetAsync(created.Headers.Location)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CreatePlan_ForAnUnknownPackage_Is404AndCreatesNothing()
    {
        await DetailOfNotFoundAsync(await _client.PostAsJsonAsync("/api/rollout/plans", new { nodeId = "Left.Pad", targetVersion = "2.0.0" }));

        (await _client.GetFromJsonAsync<JsonElement>("/api/rollout/plans/active")).GetArrayLength().Should().Be(0);
    }

    // ── MCP, Swagger and configuration ──────────────────────

    [Fact]
    public async Task McpRiskCheck_ReturnsTheReasoning_AndAnErrorForUnknownPackages()
    {
        await IngestSerilogAsync();

        var ok = await _client.PostAsJsonAsync("/mcp/tools/dependency_risk_check/execute", new { packageId = "Serilog", targetVersion = "4.0.0" });
        var unknown = await _client.PostAsJsonAsync("/mcp/tools/dependency_risk_check/execute", new { packageId = "Left.Pad", targetVersion = "2.0.0" });

        var content = (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("content").GetString()!;
        content.Should().Contain("Major version bump detected").And.Contain("\"Weights\"");
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unknown.Content.ReadAsStringAsync()).Should().Contain("not in the knowledge graph");
    }

    [Fact]
    public async Task SwaggerDocument_Loads()
    {
        (await _client.GetAsync("/swagger/v1/swagger.json")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void ApiDiffEnabled_TurnsPublicApiComparisonOnAndOff()
    {
        using var enabled = CreateApi(apiDiff: true);

        enabled.Services.GetService<IApiSurfaceComparer>().Should().BeOfType<CachedApiSurfaceComparer>();
        _factory.Services.GetService<IApiSurfaceComparer>().Should().BeNull();
    }
}
