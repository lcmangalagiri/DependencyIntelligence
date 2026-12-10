namespace DependencyIntelligence.Core.Models;

/// <summary>
/// Builds stable graph node IDs for package versions discovered by scanning repositories.
/// </summary>
public static class NodeIds
{
    public static string For(string ecosystem, string name, string version)
        => $"{ecosystem}:{name}@{version}".ToLowerInvariant();
}
