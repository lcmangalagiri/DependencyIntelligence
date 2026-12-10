using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text;
using Xunit;

namespace DependencyIntelligence.Tests;

public class FixVersionAndWeightsTests
{
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);

    private sealed class StubVulnerabilityService(VulnerabilityReport report) : IVulnerabilityService
    {
        public Task<VulnerabilityReport> QueryAsync(string packageName, string version, string ecosystem) => Task.FromResult(report);
    }

    private static VulnerabilityEntry Advisory(string id, VulnerabilitySeverity severity, params string[] fixedVersions) => new()
    {
        Id = id, Severity = severity, FixedVersion = fixedVersions.FirstOrDefault(), FixedVersions = fixedVersions.ToList()
    };

    private static VulnerabilityReport ReportOf(params VulnerabilityEntry[] advisories) => new()
    {
        PackageName = "pkg", Version = "2.1.0", Ecosystem = "NuGet", Vulnerabilities = advisories.ToList()
    };

    // ── version comparison ──────────────────────────────────

    [Theory]
    [InlineData("1.10.0", "1.9.0", 1)]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("1.0", "1.0.0", 0)]
    [InlineData("^2.0", "2.0.0", 0)]
    [InlineData("1.0.0-beta.1", "1.0.0", -1)]
    [InlineData("2.0.0", "1.99.99", 1)]
    public void Compare_OrdersVersionsNumerically(string a, string b, int expectedSign)
    {
        Math.Sign(VersionComparison.Compare(a, b)).Should().Be(expectedSign);
    }

    // ── minimum fixed version ───────────────────────────────

    [Fact]
    public void SuggestMinimumFixedVersion_PicksNearestFixAboveTargetPerAdvisory_ThenTheHighest()
    {
        var report = ReportOf(
            Advisory("A", VulnerabilitySeverity.High, "1.5.2", "2.3.1"),   // 2.x target needs 2.3.1, not the 1.x fix
            Advisory("B", VulnerabilitySeverity.Medium, "2.2.0"));

        VulnerabilityScoring.SuggestMinimumFixedVersion(report, "2.1.0").Should().Be("2.3.1");
    }

    [Fact]
    public void SuggestMinimumFixedVersion_ReturnsNullWhenNoFixAboveTarget()
    {
        var report = ReportOf(Advisory("A", VulnerabilitySeverity.High, "1.5.2"));

        VulnerabilityScoring.SuggestMinimumFixedVersion(report, "2.1.0").Should().BeNull();
        VulnerabilityScoring.SuggestMinimumFixedVersion(ReportOf(Advisory("B", VulnerabilitySeverity.High)), "2.1.0").Should().BeNull();
    }

    [Fact]
    public void SuggestMinimumFixedVersion_FallsBackToTheSingleFixedVersionField()
    {
        var legacy = new VulnerabilityEntry { Id = "C", Severity = VulnerabilitySeverity.High, FixedVersion = "3.0.0" };

        VulnerabilityScoring.SuggestMinimumFixedVersion(ReportOf(legacy), "2.1.0").Should().Be("3.0.0");
    }

    [Fact]
    public void SuggestMinimumFixedVersion_IgnoresReportsWithoutData()
    {
        var report = ReportOf(Advisory("A", VulnerabilitySeverity.High, "9.9.9"));
        report.DataAvailable = false;

        VulnerabilityScoring.SuggestMinimumFixedVersion(report, "2.1.0").Should().BeNull();
    }

    [Fact]
    public async Task ComputeRisk_ReportsAdvisoriesAndTheVersionThatClearsThem()
    {
        await _graph.AddNodeAsync(new DependencyNode { Id = "pkg", Name = "pkg", Version = "2.0.0", Ecosystem = "NuGet", LastUpdated = DateTimeOffset.UtcNow });
        var sut = new RiskEngineService(_graph,
            new StubVulnerabilityService(ReportOf(Advisory("GHSA-1", VulnerabilitySeverity.High, "2.3.1"))),
            NullLogger<RiskEngineService>.Instance);

        var risk = await sut.ComputeRiskAsync("pkg", "2.1.0");

        risk.AdvisoryIds.Should().Equal("GHSA-1");
        risk.SuggestedMinimumVersion.Should().Be("2.3.1");
        risk.RiskFactors.Should().Contain(f => f.Contains("Upgrading to 2.3.1 or later clears them"));
    }

    [Fact]
    public async Task ComputeRisk_AdvisoryWithoutFix_SaysSo()
    {
        await _graph.AddNodeAsync(new DependencyNode { Id = "pkg", Name = "pkg", Version = "2.0.0", Ecosystem = "NuGet", LastUpdated = DateTimeOffset.UtcNow });
        var sut = new RiskEngineService(_graph,
            new StubVulnerabilityService(ReportOf(Advisory("GHSA-2", VulnerabilitySeverity.High))),
            NullLogger<RiskEngineService>.Instance);

        var risk = await sut.ComputeRiskAsync("pkg", "2.1.0");

        risk.SuggestedMinimumVersion.Should().BeNull();
        risk.RiskFactors.Should().Contain(f => f.Contains("names no fixed version"));
    }

    // ── configurable weights ────────────────────────────────

    [Fact]
    public void Options_NormalizeToSumOne_AndKeepProportions()
    {
        var normalized = new RiskEngineOptions
        {
            BreakingChangeWeight = 3, SecurityWeight = 2, StabilityWeight = 1, ComplexityWeight = 1, BlastRadiusWeight = 3
        }.Normalized();

        (normalized.BreakingChangeWeight + normalized.SecurityWeight + normalized.StabilityWeight
            + normalized.ComplexityWeight + normalized.BlastRadiusWeight).Should().BeApproximately(1.0, 1e-9);
        normalized.BreakingChangeWeight.Should().BeApproximately(0.3, 1e-9);
        normalized.SecurityWeight.Should().BeApproximately(0.2, 1e-9);
    }

    [Fact]
    public void Options_UnusableWeights_FallBackToDefaultsInsteadOfProducingNaN()
    {
        var normalized = new RiskEngineOptions
        {
            BreakingChangeWeight = 0, SecurityWeight = -1, StabilityWeight = 0, ComplexityWeight = 0, BlastRadiusWeight = 0
        }.Normalized();

        normalized.BreakingChangeWeight.Should().Be(0.3);
        normalized.SecurityWeight.Should().Be(0.2);
    }

    [Fact]
    public async Task Weights_ChangeTheOverallScore()
    {
        await _graph.AddNodeAsync(new DependencyNode { Id = "pkg", Name = "pkg", Version = "1.0.0", Ecosystem = "NuGet", LastUpdated = DateTimeOffset.UtcNow });
        var cleanReport = ReportOf();

        var breakingOnly = new RiskEngineService(_graph, new StubVulnerabilityService(cleanReport),
            NullLogger<RiskEngineService>.Instance, null,
            new RiskEngineOptions { BreakingChangeWeight = 1, SecurityWeight = 0, StabilityWeight = 0, ComplexityWeight = 0, BlastRadiusWeight = 0 });
        var securityOnly = new RiskEngineService(_graph, new StubVulnerabilityService(cleanReport),
            NullLogger<RiskEngineService>.Instance, null,
            new RiskEngineOptions { BreakingChangeWeight = 0, SecurityWeight = 1, StabilityWeight = 0, ComplexityWeight = 0, BlastRadiusWeight = 0 });

        // A major bump has breaking risk 0.9; a clean package has security risk 0.05
        (await breakingOnly.ComputeRiskAsync("pkg", "2.0.0")).OverallScore.Should().BeApproximately(0.9, 1e-9);
        (await securityOnly.ComputeRiskAsync("pkg", "2.0.0")).OverallScore.Should().BeApproximately(0.05, 1e-9);
    }

    // ── OSV mapping ─────────────────────────────────────────

    private sealed class FixedBodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task Osv_CollectsEveryFixedVersion_AndSkipsGitCommitRanges()
    {
        const string body = """
            {"vulns":[{"id":"GHSA-x","affected":[
              {"ranges":[{"type":"SEMVER","events":[{"introduced":"1.0.0"},{"fixed":"1.5.2"}]}]},
              {"ranges":[{"type":"SEMVER","events":[{"introduced":"2.0.0"},{"fixed":"2.3.1"}]}]},
              {"ranges":[{"type":"GIT","events":[{"introduced":"0"},{"fixed":"abcdef0123456789abcdef0123456789abcdef01"}]}]}
            ]}]}
            """;
        var service = new OsvVulnerabilityService(new HttpClient(new FixedBodyHandler(body)), NullLogger<OsvVulnerabilityService>.Instance);

        var report = await service.QueryAsync("pkg", "2.1.0", "NuGet");

        var advisory = report.Vulnerabilities.Should().ContainSingle().Subject;
        advisory.FixedVersions.Should().Equal("1.5.2", "2.3.1");
        advisory.FixedVersion.Should().Be("1.5.2");
        VulnerabilityScoring.SuggestMinimumFixedVersion(report, "2.1.0").Should().Be("2.3.1");
    }
}
