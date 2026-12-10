using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class RiskEngineServiceTests
{
    private readonly KnowledgeGraphService _graph;
    private readonly RiskEngineService _sut;

    public RiskEngineServiceTests()
    {
        _graph = new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance);
        _sut = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);
    }

    [Fact]
    public async Task ComputeRisk_MajorVersionBump_ReturnsCriticalOrHigh()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "tokio", Name = "tokio", Version = "1.35.0", Ecosystem = "Cargo",
            LastUpdated = DateTimeOffset.UtcNow.AddDays(-30)
        });

        // Add many dependents to increase blast radius
        for (int i = 0; i < 60; i++)
        {
            await _graph.AddEdgeAsync(new DependencyEdge
            {
                Id = $"edge-{i}", SourceNodeId = $"consumer-{i}", TargetNodeId = "tokio",
                Type = DependencyType.Direct
            });
            await _graph.IngestRepositoryAsync(
                new RepositoryInfo { Id = $"repo-{i}", Name = $"Repo{i}", DependencyNodeIds = [$"consumer-{i}"] },
                []);
        }

        var risk = await _sut.ComputeRiskAsync("tokio", "2.0.0");

        risk.BreakingChangeRisk.Should().Be(0.9);
        risk.Level.Should().BeOneOf(RiskLevel.High, RiskLevel.Critical);
        risk.OverallScore.Should().BeGreaterThan(0.5);
        risk.RiskFactors.Should().Contain(f => f.Contains("Major version bump"));
    }

    [Fact]
    public async Task ComputeRisk_PatchBump_ReturnsLow()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "serde", Name = "serde", Version = "1.0.180", Ecosystem = "Cargo",
            LastUpdated = DateTimeOffset.UtcNow.AddDays(-10)
        });

        var risk = await _sut.ComputeRiskAsync("serde", "1.0.195");

        risk.BreakingChangeRisk.Should().Be(0.1);
        risk.Level.Should().Be(RiskLevel.Low);
        risk.OverallScore.Should().BeLessThan(0.25);
    }

    [Fact]
    public async Task ComputeRisk_MinorBump_ReturnsMediumOrLow()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "reqwest", Name = "reqwest", Version = "0.11.0", Ecosystem = "Cargo",
            LastUpdated = DateTimeOffset.UtcNow.AddDays(-60)
        });

        var risk = await _sut.ComputeRiskAsync("reqwest", "0.12.0");

        risk.BreakingChangeRisk.Should().Be(0.3);
        risk.Level.Should().BeOneOf(RiskLevel.Low, RiskLevel.Medium);
    }

    [Fact]
    public async Task ComputeRisk_StalePackage_HasHighStabilityRisk()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "old-lib", Name = "old-lib", Version = "1.0.0", Ecosystem = "NuGet",
            LastUpdated = DateTimeOffset.UtcNow.AddDays(-400)
        });

        var risk = await _sut.ComputeRiskAsync("old-lib", "1.0.1");

        risk.StabilityRisk.Should().Be(0.8);
        risk.RiskFactors.Should().Contain(f => f.Contains("not been updated"));
    }

    [Fact]
    public async Task ComputeRisk_HighFanIn_HasHighComplexityRisk()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "core-lib", Name = "core-lib", Version = "1.0.0", Ecosystem = "NuGet",
            LastUpdated = DateTimeOffset.UtcNow
        });

        for (int i = 0; i < 25; i++)
        {
            await _graph.AddEdgeAsync(new DependencyEdge
            {
                Id = $"e-{i}", SourceNodeId = $"dep-{i}", TargetNodeId = "core-lib",
                Type = DependencyType.Direct
            });
        }

        var risk = await _sut.ComputeRiskAsync("core-lib", "1.1.0");

        risk.ComplexityRisk.Should().Be(0.6);
        risk.RiskFactors.Should().Contain(f => f.Contains("High fan-in"));
    }

    [Fact]
    public async Task AnalyzeImpact_ReturnsAffectedReposAndTeams()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "serde", Name = "serde", Version = "1.0", Ecosystem = "Cargo",
            LastUpdated = DateTimeOffset.UtcNow
        });

        await _graph.IngestRepositoryAsync(
            new RepositoryInfo
            {
                Id = "repo1", Name = "PlatformCore", Team = "Platform",
                BuildPipeline = "platform-ci", DependencyNodeIds = ["serde"]
            }, []);
        await _graph.IngestRepositoryAsync(
            new RepositoryInfo
            {
                Id = "repo2", Name = "BackendApi", Team = "Backend",
                BuildPipeline = "backend-ci", DependencyNodeIds = ["serde"]
            }, []);

        var impact = await _sut.AnalyzeImpactAsync("serde", "1.0", "2.0");

        impact.AffectedRepositories.Should().HaveCount(2);
        impact.AffectedTeams.Should().Contain(["Platform", "Backend"]);
        impact.AffectedPipelines.Should().HaveCount(2);
        impact.AggregateRisk.Should().NotBeNull();
    }

    [Fact]
    public async Task PredictBreakingChange_MajorBump_ReturnsTrue()
    {
        await _graph.AddNodeAsync(new DependencyNode { Id = "lib", Name = "lib", Version = "1.0.0" });

        var result = await _sut.PredictBreakingChangeAsync("lib", "1.0.0", "2.0.0");

        result.Should().BeTrue();
    }

    [Fact]
    public async Task PredictBreakingChange_PatchBump_ReturnsFalse()
    {
        await _graph.AddNodeAsync(new DependencyNode { Id = "lib", Name = "lib", Version = "1.0.0" });

        var result = await _sut.PredictBreakingChangeAsync("lib", "1.0.0", "1.0.1");

        result.Should().BeFalse();
    }

    [Fact]
    public async Task ComputeRisk_BlastRadius_ScalesWithRepoCount()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "pkg", Name = "pkg", Version = "1.0", LastUpdated = DateTimeOffset.UtcNow
        });

        for (int i = 0; i < 25; i++)
        {
            await _graph.IngestRepositoryAsync(
                new RepositoryInfo { Id = $"repo-{i}", Name = $"Repo{i}", DependencyNodeIds = ["pkg"] },
                []);
        }

        var risk = await _sut.ComputeRiskAsync("pkg", "1.1.0");

        risk.BlastRadius.Should().Be(0.5); // 25/50 = 0.5
    }

    [Fact]
    public async Task ComputeRisk_BlastRadius_CapsAtOne()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "pkg", Name = "pkg", Version = "1.0", LastUpdated = DateTimeOffset.UtcNow
        });

        for (int i = 0; i < 60; i++)
        {
            await _graph.IngestRepositoryAsync(
                new RepositoryInfo { Id = $"repo-{i}", Name = $"Repo{i}", DependencyNodeIds = ["pkg"] },
                []);
        }

        var risk = await _sut.ComputeRiskAsync("pkg", "1.1.0");

        risk.BlastRadius.Should().Be(1.0); // Min(1.0, 60/50) = 1.0
    }
}
