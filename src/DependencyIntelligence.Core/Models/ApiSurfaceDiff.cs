namespace DependencyIntelligence.Core.Models;

/// <summary>
/// Result of comparing the public API of two versions of a package.
/// </summary>
public sealed class ApiSurfaceDiff
{
    /// <summary>
    /// Public members (or type shapes) present in the old version and missing in the new one.
    /// A changed signature shows up here as the old signature being removed.
    /// </summary>
    public IReadOnlyList<string> Removed { get; init; } = [];

    /// <summary>
    /// Number of public members that exist only in the new version. Additions are not breaking for callers.
    /// </summary>
    public int AddedCount { get; init; }

    /// <summary>
    /// The target framework whose assemblies were compared, for example "net8.0".
    /// </summary>
    public string? Framework { get; init; }

    /// <summary>
    /// True when something callers could rely on is gone or changed. This detects source and binary breaks in the
    /// public API only; it cannot see behavior changes, so "false" does not mean "safe".
    /// </summary>
    public bool IsBreaking => Removed.Count > 0;
}
