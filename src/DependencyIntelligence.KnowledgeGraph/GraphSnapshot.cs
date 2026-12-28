using System.Text.Json;
using System.Text.Json.Serialization;
using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.KnowledgeGraph;

/// <summary>
/// Serializable copy of the whole graph. Also the exchange format between the API
/// (which can export it) and the PR agent (which can load it for org-wide blast radius).
/// </summary>
public sealed class GraphSnapshot
{
    public int SchemaVersion { get; init; } = 1;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public List<DependencyNode> Nodes { get; init; } = [];
    public List<DependencyEdge> Edges { get; init; } = [];
    public List<RepositoryInfo> Repositories { get; init; } = [];
}

/// <summary>
/// Reads and writes <see cref="GraphSnapshot"/> as a JSON file. Writes go to a temp file first
/// and are moved into place, so a crash mid-save never leaves a truncated snapshot behind.
/// </summary>
public static class JsonGraphSnapshotStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true, // the API exports camelCase, files are saved in PascalCase
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task SaveAsync(string path, GraphSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = fullPath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, snapshot, Options, cancellationToken);
        }

        File.Move(tempPath, fullPath, overwrite: true);
    }

    /// <summary>
    /// Returns null when the file does not exist.
    /// </summary>
    public static async Task<GraphSnapshot?> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
            return null;

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<GraphSnapshot>(stream, Options, cancellationToken);
    }
}
