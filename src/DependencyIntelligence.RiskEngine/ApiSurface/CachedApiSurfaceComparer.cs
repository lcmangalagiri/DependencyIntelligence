using System.Collections.Concurrent;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.RiskEngine.ApiSurface;

/// <summary>
/// Makes API comparison suitable for a long-running host. The package comparers keep every downloaded API surface
/// (and every failed download) for their lifetime, which is fine for one PR run but not for a server. This creates a
/// fresh comparer per comparison and keeps only the resulting diffs: published versions never change, so a diff stays valid.
/// </summary>
public sealed class CachedApiSurfaceComparer : IApiSurfaceComparer
{
    private readonly Func<IApiSurfaceComparer> _createInner;
    private readonly TimeSpan _timeout;
    private readonly int _capacity;
    private readonly ConcurrentDictionary<string, ApiSurfaceDiff> _diffs = new();

    public CachedApiSurfaceComparer(Func<IApiSurfaceComparer> createInner, TimeSpan? timeout = null, int capacity = 200)
    {
        _createInner = createInner;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _capacity = Math.Max(1, capacity);
    }

    /// <exception cref="TimeoutException">The comparison took too long; the risk engine then uses version-based signals.</exception>
    public async Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion)
    {
        var key = $"{ecosystem}|{package}|{fromVersion}|{toVersion}".ToLowerInvariant();
        if (_diffs.TryGetValue(key, out var cached)) return cached;

        var diff = await _createInner().CompareAsync(ecosystem, package, fromVersion, toVersion).WaitAsync(_timeout);

        // "Not possible" is not cached: it can be a network failure or a version that is not published yet
        if (diff is null) return null;

        if (_diffs.Count >= _capacity) _diffs.Clear();
        _diffs[key] = diff;
        return diff;
    }
}
