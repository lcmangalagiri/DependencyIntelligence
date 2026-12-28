using System.Text.Json;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.McpServer;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.Rollout;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class McpToolsTests
{
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);
    private readonly RolloutService _rollout;
    private readonly DependencyIntelligenceMcpTools _sut;

    public McpToolsTests()
    {
        var risk = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);
        _rollout = new RolloutService(_graph, risk, NullLogger<RolloutService>.Instance);
        _sut = new DependencyIntelligenceMcpTools(_graph, risk, _rollout);
    }

    private async Task<string> AddAsync(string name, string version, string ecosystem = "NuGet")
    {
        var id = NodeIds.For(ecosystem, name, version);
        await _graph.AddNodeAsync(new DependencyNode { Id = id, Name = name, Version = version, Ecosystem = ecosystem, LastUpdated = DateTimeOffset.UtcNow });
        return id;
    }

    private Task<McpToolResult> CallAsync(string tool, object args)
        => _sut.ExecuteToolAsync(tool, JsonSerializer.SerializeToElement(args));

    private static JsonElement Parse(McpToolResult result)
    {
        result.IsError.Should().BeFalse(result.Content);
        return JsonSerializer.Deserialize<JsonElement>(result.Content);
    }

    // ── finding the package ─────────────────────────────────

    [Theory]
    [InlineData("Newtonsoft.Json")]
    [InlineData("newtonsoft.json")]
    [InlineData("nuget:newtonsoft.json@13.0.3")]
    [InlineData("NuGet:Newtonsoft.Json@13.0.3")]
    public async Task RiskCheck_FindsThePackageByNameOrId(string packageId)
    {
        var id = await AddAsync("Newtonsoft.Json", "13.0.3");
        await AddAsync("Newtonsoft.Json.Bson", "1.0.2");

        var risk = Parse(await CallAsync("dependency_risk_check", new { packageId, targetVersion = "14.0.0" }));

        risk.GetProperty("TargetNodeId").GetString().Should().Be(id);
        risk.GetProperty("RiskFactors").EnumerateArray().Select(f => f.GetString()).Should().Contain("Major version bump detected");
    }

    [Theory]
    [InlineData("dependency_risk_check")]
    [InlineData("dependency_risk_history")]
    [InlineData("dependency_impact")]
    [InlineData("rollout_plan_create")]
    public async Task UnknownPackage_IsAnErrorInsteadOfALowScore(string tool)
    {
        var similar = await AddAsync("Newtonsoft.Json.Bson", "1.0.2");

        var result = await CallAsync(tool, new { packageId = "Newtonsoft.Json", targetVersion = "14.0.0", fromVersion = "13.0.3", toVersion = "14.0.0" });

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("not in the knowledge graph").And.Contain(similar);
        (await _rollout.GetActivePlansAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task NameWithSeveralVersions_AsksForAnIdInsteadOfGuessing()
    {
        var older = await AddAsync("Serilog", "3.1.1");
        var newer = await AddAsync("Serilog", "4.0.0");

        var result = await CallAsync("dependency_risk_check", new { packageId = "Serilog", targetVersion = "4.1.0" });

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain(older).And.Contain(newer);
    }

    [Fact]
    public async Task Impact_UsesFromVersionToPickTheRightEntry()
    {
        var older = await AddAsync("Serilog", "3.1.1");
        var newer = await AddAsync("Serilog", "4.0.0");

        var impact = Parse(await CallAsync("dependency_impact", new { packageId = "Serilog", fromVersion = "3.1.1", toVersion = "4.1.0" }));
        var missing = await CallAsync("dependency_impact", new { packageId = "Serilog", fromVersion = "2.0.0", toVersion = "4.1.0" });

        impact.GetProperty("DependencyNodeId").GetString().Should().Be(older);
        missing.IsError.Should().BeTrue();
        missing.Content.Should().Contain("not at version 2.0.0").And.Contain(older).And.Contain(newer);
    }

    // ── explaining the score ────────────────────────────────

    [Fact]
    public async Task RiskCheck_NamesTheLevel_AndReturnsWeightsThatReproduceTheScore()
    {
        await AddAsync("Serilog", "3.1.1");

        var risk = Parse(await CallAsync("dependency_risk_check", new { packageId = "Serilog", targetVersion = "4.0.0" }));

        risk.GetProperty("Level").GetString().Should().BeOneOf(Enum.GetNames<RiskLevel>());
        var weights = risk.GetProperty("Weights");
        double Part(string component, string weight) => risk.GetProperty(component).GetDouble() * weights.GetProperty(weight).GetDouble();
        var sum = Part("BreakingChangeRisk", "BreakingChange") + Part("SecurityRisk", "Security") + Part("StabilityRisk", "Stability")
                  + Part("ComplexityRisk", "Complexity") + Part("BlastRadius", "BlastRadius");
        sum.Should().BeApproximately(risk.GetProperty("OverallScore").GetDouble(), 1e-9);
    }

    [Fact]
    public async Task RiskHistory_ReturnsEarlierScoresNewestFirst_WithoutAddingOne()
    {
        await AddAsync("Serilog", "3.1.1");
        Parse(await CallAsync("dependency_risk_history", new { packageId = "Serilog" })).GetArrayLength().Should().Be(0);
        await CallAsync("dependency_risk_check", new { packageId = "Serilog", targetVersion = "3.1.2" });
        await CallAsync("dependency_risk_check", new { packageId = "Serilog", targetVersion = "4.0.0" });

        var all = Parse(await CallAsync("dependency_risk_history", new { packageId = "Serilog" }));
        var latest = Parse(await CallAsync("dependency_risk_history", new { packageId = "Serilog", count = 1 }));

        all.GetArrayLength().Should().Be(2);
        latest.GetArrayLength().Should().Be(1);
        latest[0].GetProperty("MajorVersionBump").GetBoolean().Should().BeTrue();
        latest[0].GetProperty("Level").ValueKind.Should().Be(JsonValueKind.String);
    }

    [Fact]
    public async Task EveryToolInTheManifest_CanBeExecuted()
    {
        await AddAsync("Serilog", "3.1.1");
        var args = new { packageId = "Serilog", targetVersion = "4.0.0", fromVersion = "3.1.1", toVersion = "4.0.0", query = "Serilog", repositoryId = "repo" };

        foreach (var tool in DependencyIntelligenceMcpTools.GetManifest().Tools)
            (await CallAsync(tool.Name, args)).Content.Should().NotContain("Unknown tool");
    }
}
