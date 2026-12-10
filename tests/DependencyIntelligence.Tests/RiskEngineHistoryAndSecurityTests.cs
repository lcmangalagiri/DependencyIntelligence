using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class RiskEngineHistoryAndSecurityTests
{
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);

    private sealed class StubVulnerabilityService(VulnerabilityReport report) : IVulnerabilityService
    {
        public Task<VulnerabilityReport> QueryAsync(string packageName, string version, string ecosystem)
            => Task.FromResult(report);
    }

    private RiskEngineService EngineWith(VulnerabilityReport report)
        => new(_graph, new StubVulnerabilityService(report), NullLogger<RiskEngineService>.Instance);

    private Task AddNodeAsync(string id = "pkg", string version = "1.0.0")
        => _graph.AddNodeAsync(new DependencyNode
        {
            Id = id, Name = id, Version = version, Ecosystem = "NuGet", LastUpdated = DateTimeOffset.UtcNow
        });

    [Fact]
    public async Task History_ReturnsNewestFirst_AndHonorsCount()
    {
        await AddNodeAsync();
        var sut = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);

        await sut.ComputeRiskAsync("pkg", "1.0.1");
        await sut.ComputeRiskAsync("pkg", "1.0.2");
        await sut.ComputeRiskAsync("pkg", "2.0.0");

        var history = await sut.GetHistoricalRiskAsync("pkg", 2);

        history.Should().HaveCount(2);
        history[0].Id.Should().Contain("2.0.0");
        history[1].Id.Should().Contain("1.0.2");
    }

    [Fact]
    public async Task History_UnknownNode_ReturnsEmpty()
    {
        var sut = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);

        (await sut.GetHistoricalRiskAsync("never-scored")).Should().BeEmpty();
    }

    [Fact]
    public void HistoryStore_IsBoundedPerNode()
    {
        var store = new InMemoryRiskHistoryStore(maxPerNode: 3);

        for (var i = 0; i < 10; i++)
            store.Append(new RiskScore { Id = $"s{i}", TargetNodeId = "pkg" });

        var recent = store.GetRecent("pkg", 100);
        recent.Should().HaveCount(3);
        recent.Select(s => s.Id).Should().Equal("s9", "s8", "s7");
    }

    [Fact]
    public async Task ComputeRisk_StoresLatestScoreOnNode()
    {
        await AddNodeAsync();
        var sut = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);

        var score = await sut.ComputeRiskAsync("pkg", "1.0.1");

        (await _graph.GetNodeAsync("pkg"))!.LatestRiskScore.Should().BeSameAs(score);
    }

    [Theory]
    [InlineData("^18.2.0", "^19.0.0", true)]
    [InlineData("^18.2.0", "^18.3.0", false)]
    [InlineData("~1.4.0", "2.0.0", true)]
    [InlineData("1.0.0-beta.1", "2.0.0", true)]
    [InlineData("1.0.0", "1.0.1", false)]
    public async Task PredictBreakingChange_HandlesRangePrefixesAndPrereleases(string from, string to, bool expected)
    {
        var sut = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);

        (await sut.PredictBreakingChangeAsync("pkg", from, to)).Should().Be(expected);
    }

    [Fact]
    public async Task ComputeRisk_WhenVulnerabilityDataUnavailable_FlagsItInsteadOfAssumingSafe()
    {
        await AddNodeAsync();
        var sut = EngineWith(new VulnerabilityReport
        {
            PackageName = "pkg", Version = "1.0.1", Ecosystem = "vcpkg",
            DataAvailable = false,
            Notice = "No vulnerability data source for ecosystem 'vcpkg' (pkg); security risk not assessed"
        });

        var risk = await sut.ComputeRiskAsync("pkg", "1.0.1");

        risk.SecurityRisk.Should().Be(VulnerabilityScoring.DataUnavailable);
        risk.SecurityRisk.Should().BeGreaterThan(VulnerabilityScoring.NoKnownVulnerabilities);
        risk.RiskFactors.Should().Contain(f => f.Contains("security risk not assessed"));
    }

    [Fact]
    public async Task ComputeRisk_WithKnownVulnerability_RaisesSecurityRisk()
    {
        await AddNodeAsync();
        var sut = EngineWith(new VulnerabilityReport
        {
            PackageName = "pkg", Version = "1.0.1", Ecosystem = "NuGet",
            Vulnerabilities = [new VulnerabilityEntry { Id = "CVE-TEST-1", Severity = VulnerabilitySeverity.Critical }]
        });

        var risk = await sut.ComputeRiskAsync("pkg", "1.0.1");

        risk.SecurityRisk.Should().BeGreaterThan(0.3);
        risk.RiskFactors.Should().Contain(f => f.Contains("Known vulnerabilities"));
    }

    private static VulnerabilityReport ReportWith(params VulnerabilitySeverity[] severities) => new()
    {
        PackageName = "pkg", Version = "1.0.1", Ecosystem = "NuGet",
        Vulnerabilities = severities.Select((s, i) => new VulnerabilityEntry { Id = $"CVE-TEST-{i}", Severity = s }).ToList()
    };

    [Theory]
    [InlineData(VulnerabilitySeverity.Critical)]
    [InlineData(VulnerabilitySeverity.High)]
    public async Task ComputeRisk_CriticalOrHighAdvisory_FloorsOverallRiskAtHigh(VulnerabilitySeverity severity)
    {
        // A tiny, quiet, recently updated package: the weighted average alone would be Low
        await AddNodeAsync();
        var sut = EngineWith(ReportWith(severity));

        var risk = await sut.ComputeRiskAsync("pkg", "1.0.1");

        risk.Level.Should().BeOneOf(RiskLevel.High, RiskLevel.Critical);
        risk.OverallScore.Should().BeGreaterThanOrEqualTo(0.5);
        risk.RiskFactors.Should().Contain(f => f.Contains("raised to at least High"));
    }

    [Fact]
    public async Task ComputeRisk_AdvisoryOfUnknownSeverity_FloorsAtMedium()
    {
        await AddNodeAsync();
        var sut = EngineWith(ReportWith(VulnerabilitySeverity.Unknown));

        var risk = await sut.ComputeRiskAsync("pkg", "1.0.1");

        risk.Level.Should().Be(RiskLevel.Medium);
    }

    [Fact]
    public async Task ComputeRisk_OnlyMediumOrLowAdvisories_HaveNoFloor()
    {
        await AddNodeAsync();
        var sut = EngineWith(ReportWith(VulnerabilitySeverity.Medium, VulnerabilitySeverity.Low));

        var risk = await sut.ComputeRiskAsync("pkg", "1.0.1");

        risk.Level.Should().Be(RiskLevel.Low);
        risk.RiskFactors.Should().NotContain(f => f.Contains("raised to at least"));
    }

    [Fact]
    public async Task ComputeRisk_CleanPackage_HasNoFloor()
    {
        await AddNodeAsync();
        var sut = EngineWith(ReportWith());

        var risk = await sut.ComputeRiskAsync("pkg", "1.0.1");

        risk.Level.Should().Be(RiskLevel.Low);
    }

    [Fact]
    public async Task ComputeRisk_FloorNeverLowersAnAlreadyHigherLevel()
    {
        await AddNodeAsync(version: "1.0.0");
        for (var i = 0; i < 60; i++)
        {
            await _graph.AddEdgeAsync(new DependencyEdge
            {
                Id = $"edge-{i}", SourceNodeId = $"consumer-{i}", TargetNodeId = "pkg", Type = DependencyType.Direct
            });
            await _graph.IngestRepositoryAsync(
                new RepositoryInfo { Id = $"repo-{i}", Name = $"Repo{i}", DependencyNodeIds = [$"consumer-{i}"] }, []);
        }
        var withFloor = EngineWith(ReportWith(VulnerabilitySeverity.Critical));
        var without = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);

        var floored = await withFloor.ComputeRiskAsync("pkg", "2.0.0");
        var baseline = await without.ComputeRiskAsync("pkg", "2.0.0");

        floored.Level.Should().BeOneOf(RiskLevel.High, RiskLevel.Critical);
        floored.OverallScore.Should().BeGreaterThanOrEqualTo(baseline.OverallScore);
    }

    [Fact]
    public void MinimumRiskLevel_IgnoresReportsWithoutUsableData()
    {
        var unavailable = ReportWith(VulnerabilitySeverity.Critical);
        unavailable.DataAvailable = false;

        VulnerabilityScoring.MinimumRiskLevel(unavailable).Should().BeNull();
    }

    [Fact]
    public void VulnerabilityScoring_DistinguishesCleanFromUnknown()
    {
        var clean = new VulnerabilityReport { PackageName = "p", Version = "1", Ecosystem = "NuGet" };
        var unknown = new VulnerabilityReport { PackageName = "p", Version = "1", Ecosystem = "NuGet", DataAvailable = false };

        VulnerabilityScoring.ComputeRisk(clean).Should().Be(VulnerabilityScoring.NoKnownVulnerabilities);
        VulnerabilityScoring.ComputeRisk(unknown).Should().Be(VulnerabilityScoring.DataUnavailable);
    }
}
