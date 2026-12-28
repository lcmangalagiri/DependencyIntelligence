using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Core;

/// <summary>
/// Turns what a person or an AI agent calls a package into a knowledge graph node.
/// </summary>
public static class PackageLookup
{
    /// <summary>
    /// Finds the node for an exact ID or a package name. An unknown or ambiguous package is an error rather than
    /// a guess: scoring a node that does not exist gives a low score with no reasons, which reads as "safe".
    /// </summary>
    /// <param name="currentVersion">Picks the entry when the graph has several versions of a named package.</param>
    /// <returns>The node, or an error message that names the IDs to use instead.</returns>
    public static async Task<(DependencyNode? Node, string? Error)> FindPackageAsync(
        this IKnowledgeGraphService graph, string package, string? currentVersion = null)
    {
        if (await graph.GetNodeAsync(package) is { } exact) return (exact, null);

        var similar = await graph.SearchNodesAsync(package);
        if (similar.FirstOrDefault(n => n.Id.Equals(package, StringComparison.OrdinalIgnoreCase)) is { } byId) return (byId, null);

        var named = similar.Where(n => n.Name.Equals(package, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 0)
        {
            var hint = similar.Count > 0 ? $" Similar packages: {ListIds(similar)}." : "";
            return (null, $"Package '{package}' is not in the knowledge graph, so nothing is known about its risk.{hint}");
        }

        var candidates = currentVersion is null
            ? named
            : named.Where(n => n.Version.Equals(currentVersion, StringComparison.OrdinalIgnoreCase)).ToList();

        return candidates.Count switch
        {
            1 => (candidates[0], null),
            0 => (null, $"Package '{package}' is in the knowledge graph, but not at version {currentVersion}. Use one of these IDs instead: {ListIds(named)}."),
            _ => (null, $"Package '{package}' matches several entries in the knowledge graph. Use one of these IDs instead: {ListIds(candidates)}.")
        };
    }

    private static string ListIds(IReadOnlyCollection<DependencyNode> nodes)
    {
        const int shown = 10;
        var ids = string.Join(", ", nodes.Select(n => n.Id).Order(StringComparer.Ordinal).Take(shown));
        return nodes.Count > shown ? $"{ids} and {nodes.Count - shown} more" : ids;
    }
}
