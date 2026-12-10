using System.Collections.Concurrent;
using System.IO.Compression;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.RiskEngine.ApiSurface;

/// <summary>
/// Compares the public API of two NuGet package versions by downloading both packages from nuget.org and reading
/// their assemblies. Reference assemblies (<c>ref/</c>) are preferred over implementation assemblies (<c>lib/</c>)
/// because they contain exactly the public API.
/// </summary>
public sealed class NuGetApiSurfaceComparer : IApiSurfaceComparer
{
    private const long MaxPackageBytes = 100L * 1024 * 1024;

    // Newest first: the framework a modern project most likely consumes. The first one present in both versions wins.
    private static readonly string[] FrameworkPreference =
    [
        "net10.0", "net9.0", "net8.0", "net7.0", "net6.0", "net5.0",
        "netcoreapp3.1", "netstandard2.1", "netstandard2.0", "netstandard1.6", "netstandard1.5", "netstandard1.3",
        "net48", "net472", "net471", "net47", "net462", "net461", "net46", "net45"
    ];

    private readonly HttpClient _http;
    private readonly ILogger<NuGetApiSurfaceComparer> _logger;
    private readonly ConcurrentDictionary<string, Task<Dictionary<string, HashSet<string>>?>> _packages = new();

    public NuGetApiSurfaceComparer(HttpClient http, ILogger<NuGetApiSurfaceComparer> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion)
    {
        if (!ecosystem.Equals("NuGet", StringComparison.OrdinalIgnoreCase)) return null;

        var from = Normalize(fromVersion);
        var to = Normalize(toVersion);
        if (from is null || to is null || from == to) return null;

        try
        {
            var before = await SurfacesAsync(package, from);
            var after = await SurfacesAsync(package, to);
            if (before is null || after is null) return null;

            var framework = FrameworkPreference.FirstOrDefault(f => before.ContainsKey(f) && after.ContainsKey(f))
                            ?? before.Keys.Intersect(after.Keys).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
            if (framework is null)
            {
                _logger.LogInformation("{Package} {From}→{To}: no target framework in common, API not compared", package, from, to);
                return null;
            }

            var (removed, addedCount) = ApiSurfaceComparison.Diff(before[framework], after[framework]);
            return new ApiSurfaceDiff { Removed = removed, AddedCount = addedCount, Framework = framework };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or BadImageFormatException or IOException)
        {
            _logger.LogWarning(ex, "Could not compare the API of {Package} {From}→{To}", package, from, to);
            return null;
        }
    }

    /// <summary>
    /// The flat container needs lowercase, normalized versions ("1.0.0.0" is "1.0.0"). Ranges are not versions.
    /// </summary>
    private static string? Normalize(string version)
    {
        var trimmed = version.Trim().TrimStart('^', '~', '=', 'v', 'V').ToLowerInvariant();
        if (trimmed.Length == 0 || trimmed.IndexOfAny([' ', '<', '>', '|', '*', ',', '[', '(']) >= 0) return null;

        var plus = trimmed.IndexOf('+');
        if (plus >= 0) trimmed = trimmed[..plus]; // build metadata is not part of the identity

        var core = trimmed;
        var suffix = "";
        var dash = trimmed.IndexOf('-');
        if (dash >= 0)
        {
            core = trimmed[..dash];
            suffix = trimmed[dash..];
        }

        var parts = core.Split('.').ToList();
        while (parts.Count > 3 && parts[^1] == "0") parts.RemoveAt(parts.Count - 1);
        while (parts.Count < 3) parts.Add("0");
        return string.Join('.', parts) + suffix;
    }

    private Task<Dictionary<string, HashSet<string>>?> SurfacesAsync(string package, string version)
        => _packages.GetOrAdd($"{package.ToLowerInvariant()}|{version}", _ => DownloadSurfacesAsync(package.ToLowerInvariant(), version));

    private async Task<Dictionary<string, HashSet<string>>?> DownloadSurfacesAsync(string id, string version)
    {
        var url = $"https://api.nuget.org/v3-flatcontainer/{id}/{version}/{id}.{version}.nupkg";
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength > MaxPackageBytes) return null;

        await using var network = await response.Content.ReadAsStreamAsync();
        using var buffer = new MemoryStream();
        await network.CopyToAsync(buffer);
        buffer.Position = 0;

        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);

        // framework -> (folder kind, assemblies); a ref/ folder replaces lib/ for the same framework
        var byFramework = new Dictionary<string, (bool IsRef, List<ZipArchiveEntry> Entries)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.FullName.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase)) continue;

            var segments = entry.FullName.Split('/');
            if (segments.Length != 3) continue; // lib/<tfm>/<file>.dll; deeper folders are satellite or runtime assets
            var isRef = segments[0].Equals("ref", StringComparison.OrdinalIgnoreCase);
            if (!isRef && !segments[0].Equals("lib", StringComparison.OrdinalIgnoreCase)) continue;

            var framework = segments[1];
            if (!byFramework.TryGetValue(framework, out var existing) || (isRef && !existing.IsRef))
                byFramework[framework] = (isRef, [entry]);
            else if (isRef == existing.IsRef)
                existing.Entries.Add(entry);
        }

        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (framework, (_, entries)) in byFramework)
        {
            var surface = new HashSet<string>(StringComparer.Ordinal);
            var any = false;

            foreach (var entry in entries)
            {
                await using var stream = entry.Open();
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                copy.Position = 0;

                try
                {
                    surface.UnionWith(PublicApiExtractor.Extract(copy));
                    any = true;
                }
                catch (BadImageFormatException)
                {
                    // A native or mixed-mode DLL: nothing to compare for this file
                }
            }

            if (any)
            {
                SupertypeClosure.Apply(surface); // after the union, so parents in sibling assemblies count
                result[framework] = surface;
            }
        }

        return result.Count == 0 ? null : result;
    }
}

/// <summary>
/// Limits how many package pairs one run compares, so a lockfile update touching hundreds of packages cannot trigger
/// hundreds of downloads. Comparisons beyond the budget return null and the caller falls back to other signals.
/// </summary>
public sealed class BudgetedApiSurfaceComparer : IApiSurfaceComparer
{
    private readonly IApiSurfaceComparer _inner;
    private readonly int _budget;
    private readonly ILogger? _logger;
    private int _used;
    private int _skipped;

    public BudgetedApiSurfaceComparer(IApiSurfaceComparer inner, int budget, ILogger? logger = null)
    {
        _inner = inner;
        _budget = budget;
        _logger = logger;
    }

    public int Skipped => Volatile.Read(ref _skipped);

    public async Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion)
    {
        if (Interlocked.Increment(ref _used) > _budget)
        {
            if (Interlocked.Increment(ref _skipped) == 1)
                _logger?.LogInformation("API comparison budget of {Budget} packages used up; remaining packages use version-based signals only", _budget);
            return null;
        }

        return await _inner.CompareAsync(ecosystem, package, fromVersion, toVersion);
    }
}
