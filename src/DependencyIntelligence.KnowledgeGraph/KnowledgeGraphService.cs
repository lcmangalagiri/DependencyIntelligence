using System.Collections.Concurrent;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.KnowledgeGraph;

/// <summary>
/// In-memory knowledge graph service for dependency topology analysis.
/// State can be persisted with <see cref="ExportSnapshot"/> / <see cref="ImportSnapshot"/>
/// (see <see cref="JsonGraphSnapshotStore"/>). For multi-instance deployments, back it
/// with a graph database such as Azure Cosmos DB Gremlin API or Neo4j.
/// </summary>
public sealed class KnowledgeGraphService : IKnowledgeGraphService
{
    private long _version;

    private readonly ConcurrentDictionary<string, DependencyNode> _nodes = new();
    private readonly ConcurrentDictionary<string, DependencyEdge> _edges = new();
    private readonly ConcurrentDictionary<string, RepositoryInfo> _repositories = new();

    // Reverse-adjacency indexes: O(1) lookup instead of O(E) full-edge scans
    // Forward: sourceNodeId → list of edges ("what do I depend on?")
    private readonly ConcurrentDictionary<string, List<DependencyEdge>> _forwardAdj = new();
    // Reverse: targetNodeId → list of edges ("who depends on me?")
    private readonly ConcurrentDictionary<string, List<DependencyEdge>> _reverseAdj = new();
    // Repo index: nodeId → set of repo IDs that directly consume it
    private readonly ConcurrentDictionary<string, HashSet<string>> _nodeToRepos = new();

    private readonly ILogger<KnowledgeGraphService> _logger;

    public KnowledgeGraphService(ILogger<KnowledgeGraphService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Monotonic counter incremented on every mutation; lets persistence skip unchanged saves.
    /// </summary>
    public long Version => Interlocked.Read(ref _version);

    public int NodeCount => _nodes.Count;

    public int RepositoryCount => _repositories.Count;

    /// <summary>
    /// Capture the full graph state for persistence.
    /// </summary>
    public GraphSnapshot ExportSnapshot() => new()
    {
        Nodes = _nodes.Values.ToList(),
        Edges = _edges.Values.ToList(),
        Repositories = _repositories.Values.ToList()
    };

    /// <summary>
    /// Merge a snapshot into the graph. Existing nodes and repositories with the same ID are replaced;
    /// edges that are already present are left untouched so adjacency indexes never hold duplicates.
    /// </summary>
    public void ImportSnapshot(GraphSnapshot snapshot)
    {
        foreach (var node in snapshot.Nodes)
            _nodes[node.Id] = node;

        foreach (var edge in snapshot.Edges)
        {
            if (_edges.TryAdd(edge.Id, edge))
                IndexEdge(edge);
        }

        foreach (var repository in snapshot.Repositories)
            ReplaceRepository(repository);

        Interlocked.Increment(ref _version);
        _logger.LogInformation(
            "Imported snapshot: {Nodes} nodes, {Edges} edges, {Repos} repositories",
            snapshot.Nodes.Count, snapshot.Edges.Count, snapshot.Repositories.Count);
    }

    public Task<DependencyNode?> GetNodeAsync(string nodeId)
    {
        _nodes.TryGetValue(nodeId, out var node);
        return Task.FromResult(node);
    }

    public Task<IReadOnlyList<DependencyNode>> SearchNodesAsync(string query, string? ecosystem = null)
    {
        var results = _nodes.Values
            .Where(n => n.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || n.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Where(n => ecosystem is null || string.Equals(n.Ecosystem, ecosystem, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Task.FromResult<IReadOnlyList<DependencyNode>>(results);
    }

    public Task AddNodeAsync(DependencyNode node)
    {
        _nodes[node.Id] = node;
        Interlocked.Increment(ref _version);
        _logger.LogDebug("Added node {NodeId} ({Name}@{Version})", node.Id, node.Name, node.Version);
        return Task.CompletedTask;
    }

    public Task AddEdgeAsync(DependencyEdge edge)
    {
        _edges[edge.Id] = edge;
        IndexEdge(edge);
        Interlocked.Increment(ref _version);
        return Task.CompletedTask;
    }

    private void ReplaceRepository(RepositoryInfo repository)
    {
        // A re-scan may have dropped dependencies; unlink them so affected-repo queries do not go stale
        if (_repositories.TryGetValue(repository.Id, out var previous))
        {
            var current = repository.DependencyNodeIds.ToHashSet();
            foreach (var nodeId in previous.DependencyNodeIds.Where(id => !current.Contains(id)))
            {
                if (_nodeToRepos.TryGetValue(nodeId, out var repoIds))
                    lock (repoIds) { repoIds.Remove(repository.Id); }
            }
        }

        _repositories[repository.Id] = repository;
        IndexRepository(repository);
    }

    private void IndexRepository(RepositoryInfo repository)
    {
        foreach (var nodeId in repository.DependencyNodeIds)
        {
            _nodeToRepos.AddOrUpdate(nodeId,
                _ => [repository.Id],
                (_, set) => { lock (set) { set.Add(repository.Id); } return set; });
        }
    }

    private void IndexEdge(DependencyEdge edge)
    {
        _forwardAdj.AddOrUpdate(edge.SourceNodeId,
            _ => [edge],
            (_, list) => { lock (list) { list.Add(edge); } return list; });

        _reverseAdj.AddOrUpdate(edge.TargetNodeId,
            _ => [edge],
            (_, list) => { lock (list) { list.Add(edge); } return list; });
    }

    public Task<IReadOnlyList<DependencyEdge>> GetDependenciesAsync(string nodeId, bool includeTransitive = false)
    {
        if (!_forwardAdj.TryGetValue(nodeId, out var edges))
            return Task.FromResult<IReadOnlyList<DependencyEdge>>([]);

        List<DependencyEdge> results;
        lock (edges) { results = includeTransitive ? [.. edges] : edges.Where(e => !e.IsTransitive).ToList(); }
        return Task.FromResult<IReadOnlyList<DependencyEdge>>(results);
    }

    public Task<IReadOnlyList<DependencyEdge>> GetDependentsAsync(string nodeId, bool includeTransitive = false)
    {
        if (!_reverseAdj.TryGetValue(nodeId, out var edges))
            return Task.FromResult<IReadOnlyList<DependencyEdge>>([]);

        List<DependencyEdge> results;
        lock (edges) { results = includeTransitive ? [.. edges] : edges.Where(e => !e.IsTransitive).ToList(); }
        return Task.FromResult<IReadOnlyList<DependencyEdge>>(results);
    }

    public Task<IReadOnlyList<DependencyNode>> GetTransitiveClosureAsync(string nodeId, int maxDepth = 10)
    {
        var visited = new HashSet<string>();
        var result = new List<DependencyNode>();
        var queue = new Queue<(string Id, int Depth)>();
        queue.Enqueue((nodeId, 0));

        while (queue.Count > 0)
        {
            var (currentId, depth) = queue.Dequeue();
            if (depth > maxDepth || !visited.Add(currentId)) continue;

            if (_nodes.TryGetValue(currentId, out var node) && currentId != nodeId)
                result.Add(node);

            if (_forwardAdj.TryGetValue(currentId, out var edges))
            {
                lock (edges)
                {
                    foreach (var edge in edges)
                        queue.Enqueue((edge.TargetNodeId, depth + 1));
                }
            }
        }

        return Task.FromResult<IReadOnlyList<DependencyNode>>(result);
    }

    public Task<IReadOnlyList<RepositoryInfo>> GetAffectedRepositoriesAsync(string nodeId)
    {
        var affectedRepoIds = new HashSet<string>();

        // Direct: repos that directly consume this node (O(1) lookup)
        if (_nodeToRepos.TryGetValue(nodeId, out var directRepos))
        {
            lock (directRepos) { affectedRepoIds.UnionWith(directRepos); }
        }

        // Transitive (1-level): find nodes that depend on nodeId, then find repos consuming those
        if (_reverseAdj.TryGetValue(nodeId, out var reverseEdges))
        {
            List<string> dependentNodeIds;
            lock (reverseEdges) { dependentNodeIds = reverseEdges.Select(e => e.SourceNodeId).ToList(); }

            foreach (var depId in dependentNodeIds)
            {
                if (_nodeToRepos.TryGetValue(depId, out var transitiveRepos))
                {
                    lock (transitiveRepos) { affectedRepoIds.UnionWith(transitiveRepos); }
                }
            }
        }

        var repos = affectedRepoIds
            .Select(id => _repositories.GetValueOrDefault(id))
            .Where(r => r is not null)
            .ToList();

        return Task.FromResult<IReadOnlyList<RepositoryInfo>>(repos!);
    }

    public Task<ComplexityAnalysis> AnalyzeComplexityAsync(string repositoryId)
    {
        if (!_repositories.TryGetValue(repositoryId, out var repo))
        {
            return Task.FromResult(new ComplexityAnalysis
            {
                RepositoryId = repositoryId,
                MaxDepth = 0,
                TotalNodes = 0,
                TotalEdges = 0,
                CyclomaticComplexity = 0
            });
        }

        var repoNodeIds = repo.DependencyNodeIds.ToHashSet();
        var repoEdges = new List<DependencyEdge>();
        foreach (var nid in repoNodeIds)
        {
            if (_forwardAdj.TryGetValue(nid, out var fwd))
                lock (fwd) { repoEdges.AddRange(fwd); }
        }
        var allTargets = repoEdges.Select(e => e.TargetNodeId).ToHashSet();
        var totalNodes = repoNodeIds.Count + allTargets.Count;
        var totalEdges = repoEdges.Count;

        // Compute max depth via BFS from direct dependencies
        int maxDepth = 0;
        foreach (var rootId in repo.DependencyNodeIds)
        {
            var visited = new HashSet<string>();
            var queue = new Queue<(string Id, int Depth)>();
            queue.Enqueue((rootId, 0));
            while (queue.Count > 0)
            {
                var (id, d) = queue.Dequeue();
                if (!visited.Add(id)) continue;
                maxDepth = Math.Max(maxDepth, d);
                if (_forwardAdj.TryGetValue(id, out var edges))
                    lock (edges) { foreach (var edge in edges) queue.Enqueue((edge.TargetNodeId, d + 1)); }
            }
        }

        var cyclomaticComplexity = totalEdges - totalNodes + 2.0;
        var highRiskChains = new List<string>();
        if (maxDepth > 5) highRiskChains.Add($"Deep transitive chain detected (depth={maxDepth})");
        if (cyclomaticComplexity > 20) highRiskChains.Add($"High cyclomatic complexity ({cyclomaticComplexity:F1})");

        var recommendations = new List<string>();
        if (maxDepth > 5) recommendations.Add("Consider removing unnecessary transitive layers");
        if (totalNodes > 100) recommendations.Add("Evaluate consolidating duplicate packages");

        return Task.FromResult(new ComplexityAnalysis
        {
            RepositoryId = repositoryId,
            MaxDepth = maxDepth,
            TotalNodes = totalNodes,
            TotalEdges = totalEdges,
            CyclomaticComplexity = Math.Max(0, cyclomaticComplexity),
            HighRiskChains = highRiskChains,
            SimplificationRecommendations = recommendations
        });
    }

    public Task<IReadOnlyList<DuplicateDependencyInfo>> DetectDuplicatesAsync(string? organization = null)
    {
        var repos = organization is null
            ? _repositories.Values
            : _repositories.Values.Where(r => string.Equals(r.Organization, organization, StringComparison.OrdinalIgnoreCase));

        // Group nodes by package name across repos
        var nodesByName = _nodes.Values
            .GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(n => n.Version).Distinct().Count() > 1)
            .Select(g =>
            {
                var versions = g.Select(n => n.Version).Distinct().ToList();
                var affectedRepoIds = repos
                    .Where(r => r.DependencyNodeIds.Any(id => g.Any(n => n.Id == id)))
                    .Select(r => r.Name)
                    .ToList();

                return new DuplicateDependencyInfo
                {
                    PackageName = g.Key,
                    Versions = versions,
                    AffectedRepositories = affectedRepoIds,
                    RecommendedVersion = versions.OrderByDescending(v => v, Comparer<string>.Create(VersionComparison.Compare)).First(),
                    ConsolidationStrategy = versions.Count > 3 ? "Major version alignment" : "Pin to latest stable"
                };
            })
            .ToList();

        return Task.FromResult<IReadOnlyList<DuplicateDependencyInfo>>(nodesByName);
    }

    public Task IngestRepositoryAsync(RepositoryInfo repository, IEnumerable<DependencyEdge> edges)
    {
        // Replaces the repository and refreshes the node→repo reverse index
        ReplaceRepository(repository);

        foreach (var edge in edges)
        {
            _edges[edge.Id] = edge;
            IndexEdge(edge);
        }

        Interlocked.Increment(ref _version);

        _logger.LogInformation("Ingested repository {RepoName} with dependencies", repository.Name);
        return Task.CompletedTask;
    }
}
