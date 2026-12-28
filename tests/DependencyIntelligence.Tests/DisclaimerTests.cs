using System.Text.Json;
using DependencyIntelligence.Core;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.McpServer;
using DependencyIntelligence.PrAgent;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.Rollout;
using DependencyIntelligence.SemanticKernel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Xunit;

namespace DependencyIntelligence.Tests;

public class DisclaimerTests
{
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);
    private readonly RiskEngineService _risk;
    private readonly RolloutService _rollout;

    public DisclaimerTests()
    {
        _risk = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);
        _rollout = new RolloutService(_graph, _risk, NullLogger<RolloutService>.Instance);
    }

    private Task AddNodeAsync() => _graph.AddNodeAsync(new DependencyNode
    {
        Id = "pkg", Name = "pkg", Version = "1.0.0", Ecosystem = "NuGet", LastUpdated = DateTimeOffset.UtcNow
    });

    [Fact]
    public void Disclaimer_StatesNoWarrantyAndThatLowRiskIsNotSafety()
    {
        Disclaimer.Short.Should().Contain("without warranty");
        Disclaimer.Short.Should().Contain("not a guarantee of safety");
        Disclaimer.Long.Should().Contain("does not mean a change is safe");
    }

    [Fact]
    public void ShortDisclaimer_StaysShortBecauseItRepeatsOnEveryOutput()
    {
        Disclaimer.Short.Length.Should().BeLessThan(160);
    }

    [Fact]
    public async Task McpResults_CarryTheNotice_IncludingErrors()
    {
        await AddNodeAsync();
        var tools = new DependencyIntelligenceMcpTools(_graph, _risk, _rollout);
        using var args = JsonDocument.Parse("""{"packageId":"pkg","targetVersion":"1.0.1"}""");

        var ok = await tools.ExecuteToolAsync("dependency_risk_check", args.RootElement);
        var unknown = await tools.ExecuteToolAsync("no_such_tool", args.RootElement);

        ok.Notice.Should().Be(Disclaimer.Short);
        unknown.IsError.Should().BeTrue();
        unknown.Notice.Should().Be(Disclaimer.Short);
        JsonSerializer.Serialize(ok).Should().Contain("\"Notice\":");
    }

    [Fact]
    public async Task SemanticKernelOutputs_EndWithTheNotice_AndNeverCallAnUpgradeSafe()
    {
        await AddNodeAsync();
        var plugin = new DependencyIntelligencePlugin(_graph, _risk, _rollout);

        var outputs = new[]
        {
            await plugin.AnalyzeUpgradeRiskAsync("pkg", "1.0.1"),
            await plugin.SearchDependenciesAsync("nothing-matches-this"),
            await plugin.DetectDuplicatesAsync()
        };

        foreach (var output in outputs)
        {
            output.Should().Contain(Disclaimer.Short);
            output.Should().NotContain("Safe to proceed");
        }
    }

    [Fact]
    public async Task Outputs_NoLongerContainInventedEstimates()
    {
        await AddNodeAsync();
        var plugin = new DependencyIntelligencePlugin(_graph, _risk, _rollout);
        await _graph.IngestRepositoryAsync(new RepositoryInfo { Id = "r", Name = "R", DependencyNodeIds = ["pkg"] }, []);

        var impact = await plugin.GetImpactAnalysisAsync("pkg", "1.0.0", "1.0.1");
        var plan = await plugin.CreateRolloutPlanAsync("pkg", "1.0.1");

        foreach (var output in new[] { impact, plan })
        {
            output.Should().NotContain("Estimated Upgrade Time").And.NotContain("Estimated Duration");
        }
    }

    [Fact]
    public async Task SemanticKernelPlugin_FindsPackagesByName_AndNeverScoresUnknownOnes()
    {
        await _graph.AddNodeAsync(new DependencyNode { Id = "nuget:serilog@3.1.1", Name = "Serilog", Version = "3.1.1", Ecosystem = "NuGet" });
        var plugin = new DependencyIntelligencePlugin(_graph, _risk, _rollout);

        (await plugin.AnalyzeUpgradeRiskAsync("Serilog", "4.0.0")).Should().Contain("Major version bump detected");
        (await plugin.SearchDependenciesAsync("Serilog")).Should().Contain("nuget:serilog@3.1.1");

        var unknown = new[]
        {
            await plugin.AnalyzeUpgradeRiskAsync("Left.Pad", "2.0.0"),
            await plugin.GetImpactAnalysisAsync("Left.Pad", "1.0.0", "2.0.0"),
            await plugin.CreateRolloutPlanAsync("Left.Pad", "2.0.0")
        };
        foreach (var output in unknown)
        {
            output.Should().Contain("not in the knowledge graph").And.Contain(Disclaimer.Short);
            output.Should().NotContain("Overall Risk").And.NotContain("Aggregate Risk").And.NotContain("Plan ID");
        }
        (await _rollout.GetActivePlansAsync()).Should().BeEmpty();
    }

    [Fact]
    public void PrComment_EndsWithTheNotice()
    {
        var markdown = PrCommentReporter.RenderMarkdown(new PrAnalysisReport());

        markdown.Should().Contain(Disclaimer.Short);
    }
}

public class SemanticKernelHostingTests
{
    [Fact]
    public async Task PluginRegistersWithAKernelAndIsCallableThroughIt_WithoutAnyAiConnector()
    {
        var graph = new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance);
        await graph.AddNodeAsync(new DependencyNode { Id = "pkg", Name = "Pkg", Version = "1.0.0", Ecosystem = "NuGet" });
        var risk = new RiskEngineService(graph, NullLogger<RiskEngineService>.Instance);
        var plugin = new DependencyIntelligencePlugin(graph, risk, new RolloutService(graph, risk, NullLogger<RolloutService>.Instance));

        var builder = Kernel.CreateBuilder();
        builder.Plugins.AddFromObject(plugin, "DependencyIntelligence");
        var kernel = builder.Build();

        var result = await kernel.InvokeAsync("DependencyIntelligence", "search_dependencies",
            new KernelArguments { ["query"] = "pkg" });

        kernel.Plugins["DependencyIntelligence"].Select(f => f.Name).Should().Contain(["analyze_upgrade_risk", "search_dependencies"]);
        result.ToString().Should().Contain("Pkg").And.Contain(Disclaimer.Short);
    }
}
