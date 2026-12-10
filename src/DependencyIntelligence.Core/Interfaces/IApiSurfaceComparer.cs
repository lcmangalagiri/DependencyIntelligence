using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Core.Interfaces;

/// <summary>
/// Compares the public API of two versions of a package. This is evidence about breaking changes that does not
/// depend on how the authors numbered their versions.
/// </summary>
public interface IApiSurfaceComparer
{
    /// <summary>
    /// Returns null when the comparison cannot be made (unsupported ecosystem, package not found, no shared
    /// target framework, network failure). Callers must then fall back to other signals.
    /// </summary>
    Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion);
}
