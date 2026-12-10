using System.Collections.Concurrent;
using System.IO.Compression;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.RiskEngine.ApiSurface;

/// <summary>
/// Compares the public API of two versions of a Maven artifact by downloading both JARs from Maven Central and
/// reading their class files. Package names use the OSV and Maven form "groupId:artifactId".
/// </summary>
public sealed class MavenApiSurfaceComparer : IApiSurfaceComparer
{
    private const long MaxJarBytes = 100L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly ILogger<MavenApiSurfaceComparer> _logger;
    private readonly ConcurrentDictionary<string, Task<HashSet<string>?>> _jars = new();

    public MavenApiSurfaceComparer(HttpClient http, ILogger<MavenApiSurfaceComparer> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion)
    {
        if (!ecosystem.Equals("Maven", StringComparison.OrdinalIgnoreCase)) return null;

        var coordinates = package.Split(':');
        if (coordinates.Length != 2 || coordinates.Any(string.IsNullOrWhiteSpace)) return null;

        var from = Normalize(fromVersion);
        var to = Normalize(toVersion);
        if (from is null || to is null || from == to) return null;

        try
        {
            var before = await SurfaceAsync(coordinates[0], coordinates[1], from);
            var after = await SurfaceAsync(coordinates[0], coordinates[1], to);
            if (before is null || after is null) return null;

            var (removed, addedCount) = ApiSurfaceComparison.Diff(before, after);
            return new ApiSurfaceDiff { Removed = removed, AddedCount = addedCount, Framework = "jar" };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or IOException)
        {
            _logger.LogWarning(ex, "Could not compare the API of {Package} {From}→{To}", package, from, to);
            return null;
        }
    }

    /// <summary>
    /// Only concrete release versions are comparable: ranges and SNAPSHOTs do not name a fixed JAR.
    /// </summary>
    private static string? Normalize(string version)
    {
        var trimmed = version.Trim();
        if (trimmed.Length == 0 || trimmed.IndexOfAny([' ', '[', '(', ',', '*', '$']) >= 0) return null;
        if (trimmed.EndsWith("-SNAPSHOT", StringComparison.OrdinalIgnoreCase)) return null;

        return trimmed;
    }

    private Task<HashSet<string>?> SurfaceAsync(string group, string artifact, string version)
        => _jars.GetOrAdd($"{group}:{artifact}:{version}", _ => DownloadSurfaceAsync(group, artifact, version));

    private async Task<HashSet<string>?> DownloadSurfaceAsync(string group, string artifact, string version)
    {
        var url = $"https://repo1.maven.org/maven2/{group.Replace('.', '/')}/{artifact}/{version}/{artifact}-{version}.jar";
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength > MaxJarBytes) return null;

        await using var network = await response.Content.ReadAsStreamAsync();
        using var buffer = new MemoryStream();
        await network.CopyToAsync(buffer);
        buffer.Position = 0;

        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        var surface = new HashSet<string>(StringComparer.Ordinal);
        var classes = 0;

        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.EndsWith(".class", StringComparison.Ordinal)) continue;
            if (entry.FullName.StartsWith("META-INF/", StringComparison.Ordinal)) continue; // multi-release copies, not the base API

            await using var stream = entry.Open();
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);

            try
            {
                JavaClassApiExtractor.Extract(copy.ToArray(), surface);
                classes++;
            }
            catch (InvalidDataException)
            {
                // A corrupt or unusual class file: skip it rather than lose the whole comparison
            }
        }

        if (classes == 0) return null;

        SupertypeClosure.Apply(surface);
        return surface;
    }
}

/// <summary>
/// Tries several comparers and returns the first answer. Each one decides for itself whether the package is its own.
/// </summary>
public sealed class CompositeApiSurfaceComparer : IApiSurfaceComparer
{
    private readonly IReadOnlyList<IApiSurfaceComparer> _comparers;

    public CompositeApiSurfaceComparer(params IApiSurfaceComparer[] comparers)
    {
        _comparers = comparers;
    }

    public async Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion)
    {
        foreach (var comparer in _comparers)
        {
            var diff = await comparer.CompareAsync(ecosystem, package, fromVersion, toVersion);
            if (diff is not null) return diff;
        }

        return null;
    }
}
