using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.PrAgent;
using DependencyIntelligence.RiskEngine;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public sealed class RepositoryScanAndAnalysisTests : IDisposable
{
    private readonly string _repoDir = Path.Combine(Path.GetTempPath(), "depintel-scan-" + Guid.NewGuid().ToString("N"));
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);
    private readonly RiskEngineService _risk;
    private readonly RepositoryScanner _scanner;
    private readonly PrAnalysisOrchestrator _orchestrator;

    public RepositoryScanAndAnalysisTests()
    {
        _risk = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);
        _scanner = new RepositoryScanner(new PrDiffAnalyzer(), _graph, NullLogger<RepositoryScanner>.Instance);
        _orchestrator = new PrAnalysisOrchestrator(
            new PrDiffAnalyzer(), _risk, _graph,
            NullLogger<PrAnalysisOrchestrator>.Instance);

        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoDir)) Directory.Delete(_repoDir, recursive: true);
    }

    private void WriteFile(string relativePath, string content)
    {
        var path = Path.Combine(_repoDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private const string AppCsproj = """
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <PackageReference Include="Newtonsoft.Json" Version="12.0.3" />
            <PackageReference Include="Serilog" Version="3.1.1" />
          </ItemGroup>
        </Project>
        """;

    private static PrFileDiff CsprojDiff(params string[] lines)
        => new() { Path = "src/App/App.csproj", DiffContent = string.Join('\n', lines) };

    [Fact]
    public async Task Scan_BuildsNodesAndLinksRepository_SkippingBuildOutputFolders()
    {
        WriteFile("src/App/App.csproj", AppCsproj);
        WriteFile("node_modules/left-pad/package.json", "{ \"dependencies\": { \"ignored\": \"1.0.0\" } }");
        WriteFile("src/App/bin/Debug/Other.csproj", AppCsproj.Replace("Serilog", "ShouldBeIgnored"));

        var result = await _scanner.ScanAsync(new DirectoryFileSource(_repoDir), "repo-1", "My.Repo");

        result.DependencyFiles.Should().Be(1);
        result.Packages.Should().Be(2);

        var newtonsoft = await _graph.GetNodeAsync(NodeIds.For("NuGet", "Newtonsoft.Json", "12.0.3"));
        newtonsoft.Should().NotBeNull();
        newtonsoft!.Version.Should().Be("12.0.3");

        var affected = await _graph.GetAffectedRepositoriesAsync(newtonsoft.Id);
        affected.Should().ContainSingle(r => r.Id == "repo-1" && r.Name == "My.Repo");
        (await _graph.SearchNodesAsync("ShouldBeIgnored")).Should().BeEmpty();
    }

    [Fact]
    public async Task Scan_KeepsMetadataOfNodesAlreadyInTheGraph()
    {
        var id = NodeIds.For("NuGet", "Newtonsoft.Json", "12.0.3");
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = id, Name = "Newtonsoft.Json", Version = "12.0.3", Ecosystem = "NuGet", Team = "Platform"
        });
        WriteFile("App.csproj", AppCsproj);

        await _scanner.ScanAsync(new DirectoryFileSource(_repoDir), "repo-1", "My.Repo");

        (await _graph.GetNodeAsync(id))!.Team.Should().Be("Platform");
    }

    [Fact]
    public async Task Analyze_ScoresUpgradeAgainstScannedBaseVersion()
    {
        WriteFile("src/App/App.csproj", AppCsproj);
        await _scanner.ScanAsync(new DirectoryFileSource(_repoDir), "repo-1", "My.Repo");

        var report = await _orchestrator.AnalyzeAsync([CsprojDiff(
            " <ItemGroup>",
            "-    <PackageReference Include=\"Newtonsoft.Json\" Version=\"12.0.3\" />",
            "+    <PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />",
            " </ItemGroup>")]);

        var change = report.Changes.Should().ContainSingle().Subject;
        change.Change.ChangeType.Should().Be(ChangeType.Upgraded);
        change.Risk!.TargetNodeId.Should().Be(NodeIds.For("NuGet", "Newtonsoft.Json", "12.0.3"));
        change.Risk.BreakingChangeRisk.Should().Be(0.9);
        change.Risk.RiskFactors.Should().NotContain(f => f.Contains("not in the knowledge graph"));
        change.Impact!.AffectedRepositories.Should().Contain("My.Repo");
    }

    [Fact]
    public async Task Analyze_NewDependency_IsRegisteredAndScoredByTheRealEngine()
    {
        var report = await _orchestrator.AnalyzeAsync([CsprojDiff(
            " <ItemGroup>",
            "+    <PackageReference Include=\"Polly\" Version=\"8.2.0\" />",
            " </ItemGroup>")]);

        var change = report.Changes.Should().ContainSingle().Subject;
        change.Risk.Should().NotBeNull();
        change.Risk!.RiskFactors.Should().Contain(f => f.Contains("New dependency"));
        (await _graph.SearchNodesAsync("Polly", "NuGet")).Should().ContainSingle(n => n.Version == "8.2.0");
    }

    [Fact]
    public async Task Analyze_MatchesPackagesByExactName_NotSubstring()
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "sinks", Name = "Serilog.Sinks.Console", Version = "5.0.0", Ecosystem = "NuGet"
        });

        var report = await _orchestrator.AnalyzeAsync([CsprojDiff(
            "-    <PackageReference Include=\"Serilog\" Version=\"3.0.0\" />",
            "+    <PackageReference Include=\"Serilog\" Version=\"4.0.0\" />")]);

        var change = report.Changes.Should().ContainSingle().Subject;
        change.Risk!.TargetNodeId.Should().NotBe("sinks");
        change.Risk.BreakingChangeRisk.Should().Be(0.9);
    }

    [Fact]
    public async Task Analyze_RemovedPackage_ProducesNoRiskScore()
    {
        var report = await _orchestrator.AnalyzeAsync([CsprojDiff(
            "-    <PackageReference Include=\"Moq\" Version=\"4.18.0\" />")]);

        report.Changes.Should().ContainSingle().Which.Risk.Should().BeNull();
    }
}
