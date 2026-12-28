using System.Text.Json;
using System.Text.Json.Serialization;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class KnowledgeGraphPersistenceTests
{
    private static KnowledgeGraphService NewGraph() => new(NullLogger<KnowledgeGraphService>.Instance);

    private static async Task<KnowledgeGraphService> PopulatedGraphAsync()
    {
        var graph = NewGraph();
        await graph.AddNodeAsync(new DependencyNode { Id = "a", Name = "A", Version = "1.0.0", Ecosystem = "NuGet", LastUpdated = DateTimeOffset.UtcNow });
        await graph.AddNodeAsync(new DependencyNode { Id = "b", Name = "B", Version = "2.0.0", Ecosystem = "NuGet" });
        await graph.AddEdgeAsync(new DependencyEdge { Id = "e1", SourceNodeId = "a", TargetNodeId = "b", Type = DependencyType.Direct });
        await graph.IngestRepositoryAsync(new RepositoryInfo { Id = "r1", Name = "Repo1", DependencyNodeIds = ["a"] }, []);
        return graph;
    }

    [Fact]
    public async Task Snapshot_RoundTrip_PreservesNodesEdgesAndRepositories()
    {
        var source = await PopulatedGraphAsync();

        var target = NewGraph();
        target.ImportSnapshot(source.ExportSnapshot());

        (await target.GetNodeAsync("a")).Should().NotBeNull();
        (await target.GetDependentsAsync("b")).Should().HaveCount(1);
        (await target.GetAffectedRepositoriesAsync("a")).Should().ContainSingle(r => r.Id == "r1");
    }

    [Fact]
    public async Task Snapshot_ImportedTwice_DoesNotDuplicateEdges()
    {
        var snapshot = (await PopulatedGraphAsync()).ExportSnapshot();

        var target = NewGraph();
        target.ImportSnapshot(snapshot);
        target.ImportSnapshot(snapshot);

        (await target.GetDependentsAsync("b")).Should().HaveCount(1);
    }

    [Fact]
    public async Task Version_IncreasesOnEveryMutation()
    {
        var graph = NewGraph();
        var initial = graph.Version;

        await graph.AddNodeAsync(new DependencyNode { Id = "a", Name = "A", Version = "1.0.0" });
        var afterNode = graph.Version;
        await graph.IngestRepositoryAsync(new RepositoryInfo { Id = "r", Name = "R", DependencyNodeIds = ["a"] }, []);

        afterNode.Should().BeGreaterThan(initial);
        graph.Version.Should().BeGreaterThan(afterNode);
    }

    [Fact]
    public async Task FileStore_LoadsTheCamelCaseSnapshotExportedByTheApi()
    {
        var path = Path.Combine(Path.GetTempPath(), "depintel-" + Guid.NewGuid().ToString("N") + ".json");
        var apiJson = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize((await PopulatedGraphAsync()).ExportSnapshot(), apiJson));
            var loaded = await JsonGraphSnapshotStore.LoadAsync(path);

            loaded!.Nodes.Should().Contain(n => n.Id == "a" && n.Version == "1.0.0");
            loaded.Edges.Should().ContainSingle(e => e.Type == DependencyType.Direct);
            loaded.Repositories.Should().ContainSingle(r => r.Id == "r1");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FileStore_RoundTrip_CreatesDirectoriesAndLoadsMissingFileAsNull()
    {
        var directory = Path.Combine(Path.GetTempPath(), "depintel-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "nested", "graph.json");

        try
        {
            (await JsonGraphSnapshotStore.LoadAsync(path)).Should().BeNull();

            var graph = await PopulatedGraphAsync();
            await JsonGraphSnapshotStore.SaveAsync(path, graph.ExportSnapshot());
            var loaded = await JsonGraphSnapshotStore.LoadAsync(path);

            loaded.Should().NotBeNull();
            loaded!.Nodes.Should().Contain(n => n.Id == "a" && n.Version == "1.0.0");
            loaded.Edges.Should().ContainSingle(e => e.Type == DependencyType.Direct);
            loaded.Repositories.Should().ContainSingle(r => r.Id == "r1");
            File.Exists(path + ".tmp").Should().BeFalse("the temp file is moved into place");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Reingest_WithRemovedDependency_UnlinksRepository()
    {
        var graph = await PopulatedGraphAsync();
        (await graph.GetAffectedRepositoriesAsync("a")).Should().HaveCount(1);

        await graph.IngestRepositoryAsync(new RepositoryInfo { Id = "r1", Name = "Repo1", DependencyNodeIds = [] }, []);

        (await graph.GetAffectedRepositoriesAsync("a")).Should().BeEmpty();
    }
}
