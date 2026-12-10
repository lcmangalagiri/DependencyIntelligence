using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class KnowledgeGraphServiceTests
{
    private readonly KnowledgeGraphService _sut;

    public KnowledgeGraphServiceTests()
    {
        _sut = new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance);
    }

    [Fact]
    public async Task AddNode_And_GetNode_ReturnsNode()
    {
        var node = new DependencyNode { Id = "serde", Name = "serde", Version = "1.0.195", Ecosystem = "Cargo" };

        await _sut.AddNodeAsync(node);
        var result = await _sut.GetNodeAsync("serde");

        result.Should().NotBeNull();
        result!.Name.Should().Be("serde");
        result.Version.Should().Be("1.0.195");
    }

    [Fact]
    public async Task GetNode_NotFound_ReturnsNull()
    {
        var result = await _sut.GetNodeAsync("nonexistent");
        result.Should().BeNull();
    }

    [Fact]
    public async Task SearchNodes_ByName_ReturnsMatches()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "newtonsoft-json", Name = "Newtonsoft.Json", Version = "13.0.3", Ecosystem = "NuGet" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "system-text-json", Name = "System.Text.Json", Version = "8.0.0", Ecosystem = "NuGet" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "serde-json", Name = "serde_json", Version = "1.0", Ecosystem = "Cargo" });

        var results = await _sut.SearchNodesAsync("json");

        results.Should().HaveCount(3);
    }

    [Fact]
    public async Task SearchNodes_WithEcosystemFilter_ReturnsFiltered()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "newtonsoft-json", Name = "Newtonsoft.Json", Version = "13.0.3", Ecosystem = "NuGet" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "serde-json", Name = "serde_json", Version = "1.0", Ecosystem = "Cargo" });

        var results = await _sut.SearchNodesAsync("json", "Cargo");

        results.Should().HaveCount(1);
        results[0].Ecosystem.Should().Be("Cargo");
    }

    [Fact]
    public async Task AddEdge_GetDependencies_ReturnsForwardEdges()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "app", Name = "my-app", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "serde", Name = "serde", Version = "1.0" });

        await _sut.AddEdgeAsync(new DependencyEdge
        {
            Id = "edge-1", SourceNodeId = "app", TargetNodeId = "serde",
            Type = DependencyType.Direct, IsTransitive = false
        });

        var deps = await _sut.GetDependenciesAsync("app");

        deps.Should().HaveCount(1);
        deps[0].TargetNodeId.Should().Be("serde");
    }

    [Fact]
    public async Task GetDependents_ReturnsReverseEdges()
    {
        await _sut.AddEdgeAsync(new DependencyEdge
        {
            Id = "edge-1", SourceNodeId = "app", TargetNodeId = "serde",
            Type = DependencyType.Direct, IsTransitive = false
        });
        await _sut.AddEdgeAsync(new DependencyEdge
        {
            Id = "edge-2", SourceNodeId = "lib", TargetNodeId = "serde",
            Type = DependencyType.Direct, IsTransitive = false
        });

        var dependents = await _sut.GetDependentsAsync("serde");

        dependents.Should().HaveCount(2);
        dependents.Select(e => e.SourceNodeId).Should().Contain(["app", "lib"]);
    }

    [Fact]
    public async Task GetDependents_ExcludesTransitive_WhenNotRequested()
    {
        await _sut.AddEdgeAsync(new DependencyEdge
        {
            Id = "edge-1", SourceNodeId = "app", TargetNodeId = "serde",
            Type = DependencyType.Direct, IsTransitive = false
        });
        await _sut.AddEdgeAsync(new DependencyEdge
        {
            Id = "edge-2", SourceNodeId = "lib", TargetNodeId = "serde",
            Type = DependencyType.Transitive, IsTransitive = true
        });

        var dependents = await _sut.GetDependentsAsync("serde", includeTransitive: false);

        dependents.Should().HaveCount(1);
        dependents[0].SourceNodeId.Should().Be("app");
    }

    [Fact]
    public async Task GetTransitiveClosure_ReturnsAllReachableNodes()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "A", Name = "A", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "B", Name = "B", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "C", Name = "C", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "D", Name = "D", Version = "1.0" });

        await _sut.AddEdgeAsync(new DependencyEdge { Id = "e1", SourceNodeId = "A", TargetNodeId = "B", Type = DependencyType.Direct });
        await _sut.AddEdgeAsync(new DependencyEdge { Id = "e2", SourceNodeId = "B", TargetNodeId = "C", Type = DependencyType.Direct });
        await _sut.AddEdgeAsync(new DependencyEdge { Id = "e3", SourceNodeId = "C", TargetNodeId = "D", Type = DependencyType.Direct });

        var closure = await _sut.GetTransitiveClosureAsync("A");

        closure.Should().HaveCount(3);
        closure.Select(n => n.Id).Should().Contain(["B", "C", "D"]);
    }

    [Fact]
    public async Task GetTransitiveClosure_RespectsMaxDepth()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "A", Name = "A", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "B", Name = "B", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "C", Name = "C", Version = "1.0" });

        await _sut.AddEdgeAsync(new DependencyEdge { Id = "e1", SourceNodeId = "A", TargetNodeId = "B", Type = DependencyType.Direct });
        await _sut.AddEdgeAsync(new DependencyEdge { Id = "e2", SourceNodeId = "B", TargetNodeId = "C", Type = DependencyType.Direct });

        var closure = await _sut.GetTransitiveClosureAsync("A", maxDepth: 1);

        closure.Should().HaveCount(1);
        closure[0].Id.Should().Be("B");
    }

    [Fact]
    public async Task GetAffectedRepositories_DirectDependency()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "serde", Name = "serde", Version = "1.0" });

        await _sut.IngestRepositoryAsync(
            new RepositoryInfo { Id = "repo1", Name = "PlatformCore", DependencyNodeIds = ["serde", "tokio"] },
            []);

        var repos = await _sut.GetAffectedRepositoriesAsync("serde");

        repos.Should().HaveCount(1);
        repos[0].Name.Should().Be("PlatformCore");
    }

    [Fact]
    public async Task GetAffectedRepositories_TransitiveDependency()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "serde", Name = "serde", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "tokio", Name = "tokio", Version = "1.0" });

        // tokio depends on serde
        await _sut.AddEdgeAsync(new DependencyEdge
        {
            Id = "e1", SourceNodeId = "tokio", TargetNodeId = "serde", Type = DependencyType.Direct
        });

        // Repo uses tokio (not serde directly)
        await _sut.IngestRepositoryAsync(
            new RepositoryInfo { Id = "repo1", Name = "BackendApi", DependencyNodeIds = ["tokio"] },
            []);

        var repos = await _sut.GetAffectedRepositoriesAsync("serde");

        repos.Should().HaveCount(1);
        repos[0].Name.Should().Be("BackendApi");
    }

    [Fact]
    public async Task GetAffectedRepositories_BothDirectAndTransitive()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "serde", Name = "serde", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "tokio", Name = "tokio", Version = "1.0" });

        await _sut.AddEdgeAsync(new DependencyEdge
        {
            Id = "e1", SourceNodeId = "tokio", TargetNodeId = "serde", Type = DependencyType.Direct
        });

        await _sut.IngestRepositoryAsync(
            new RepositoryInfo { Id = "repo1", Name = "DirectUser", DependencyNodeIds = ["serde"] },
            []);
        await _sut.IngestRepositoryAsync(
            new RepositoryInfo { Id = "repo2", Name = "TransitiveUser", DependencyNodeIds = ["tokio"] },
            []);

        var repos = await _sut.GetAffectedRepositoriesAsync("serde");

        repos.Should().HaveCount(2);
    }

    [Fact]
    public async Task DetectDuplicates_FindsMultipleVersions()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "json-12", Name = "Newtonsoft.Json", Version = "12.0.3", Ecosystem = "NuGet" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "json-13", Name = "Newtonsoft.Json", Version = "13.0.3", Ecosystem = "NuGet" });

        await _sut.IngestRepositoryAsync(
            new RepositoryInfo { Id = "repo1", Name = "OldRepo", DependencyNodeIds = ["json-12"] },
            []);
        await _sut.IngestRepositoryAsync(
            new RepositoryInfo { Id = "repo2", Name = "NewRepo", DependencyNodeIds = ["json-13"] },
            []);

        var duplicates = await _sut.DetectDuplicatesAsync();

        duplicates.Should().HaveCount(1);
        duplicates[0].PackageName.Should().Be("Newtonsoft.Json");
        duplicates[0].Versions.Should().HaveCount(2);
    }

    [Fact]
    public async Task AnalyzeComplexity_ComputesDepthAndEdges()
    {
        await _sut.AddNodeAsync(new DependencyNode { Id = "A", Name = "A", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "B", Name = "B", Version = "1.0" });
        await _sut.AddNodeAsync(new DependencyNode { Id = "C", Name = "C", Version = "1.0" });

        var edges = new[]
        {
            new DependencyEdge { Id = "e1", SourceNodeId = "A", TargetNodeId = "B", Type = DependencyType.Direct },
            new DependencyEdge { Id = "e2", SourceNodeId = "B", TargetNodeId = "C", Type = DependencyType.Direct }
        };

        await _sut.IngestRepositoryAsync(
            new RepositoryInfo { Id = "repo1", Name = "TestRepo", DependencyNodeIds = ["A"] },
            edges);

        var complexity = await _sut.AnalyzeComplexityAsync("repo1");

        complexity.MaxDepth.Should().Be(2);
        complexity.TotalEdges.Should().Be(1); // Only edge from A (repo's direct dep)
    }
}
