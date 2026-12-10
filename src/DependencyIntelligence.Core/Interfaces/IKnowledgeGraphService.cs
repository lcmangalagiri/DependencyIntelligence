using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Core.Interfaces;

public interface IKnowledgeGraphService
{
    Task<DependencyNode?> GetNodeAsync(string nodeId);
    Task<IReadOnlyList<DependencyNode>> SearchNodesAsync(string query, string? ecosystem = null);
    Task AddNodeAsync(DependencyNode node);
    Task AddEdgeAsync(DependencyEdge edge);
    Task<IReadOnlyList<DependencyEdge>> GetDependenciesAsync(string nodeId, bool includeTransitive = false);
    Task<IReadOnlyList<DependencyEdge>> GetDependentsAsync(string nodeId, bool includeTransitive = false);
    Task<IReadOnlyList<DependencyNode>> GetTransitiveClosureAsync(string nodeId, int maxDepth = 10);
    Task<IReadOnlyList<RepositoryInfo>> GetAffectedRepositoriesAsync(string nodeId);
    Task<ComplexityAnalysis> AnalyzeComplexityAsync(string repositoryId);
    Task<IReadOnlyList<DuplicateDependencyInfo>> DetectDuplicatesAsync(string? organization = null);
    Task IngestRepositoryAsync(RepositoryInfo repository, IEnumerable<DependencyEdge> edges);
}
