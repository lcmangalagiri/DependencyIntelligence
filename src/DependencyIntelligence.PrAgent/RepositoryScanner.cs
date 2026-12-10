using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// A readable snapshot of a repository's files: a directory on disk or a git ref.
/// </summary>
public interface IRepositoryFileSource
{
    /// <summary>
    /// Repository-relative paths using forward slashes.
    /// </summary>
    Task<IReadOnlyList<string>> ListFilesAsync();

    Task<string?> ReadAsync(string path);
}

public sealed class DirectoryFileSource : IRepositoryFileSource
{
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "target"
    };

    private readonly string _root;

    public DirectoryFileSource(string root)
    {
        _root = Path.GetFullPath(root);
    }

    public Task<IReadOnlyList<string>> ListFilesAsync()
    {
        var files = new List<string>();
        Walk(_root, files);
        return Task.FromResult<IReadOnlyList<string>>(files);
    }

    public async Task<string?> ReadAsync(string path)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_root, path));
        // Never read outside the scanned directory
        if (!fullPath.StartsWith(_root, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            return null;

        return await File.ReadAllTextAsync(fullPath);
    }

    private void Walk(string directory, List<string> files)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
            files.Add(Path.GetRelativePath(_root, file).Replace('\\', '/'));

        foreach (var subDirectory in Directory.EnumerateDirectories(directory))
        {
            if (SkippedDirectories.Contains(Path.GetFileName(subDirectory))) continue;
            Walk(subDirectory, files);
        }
    }
}

/// <summary>
/// Reads files as they exist at a git ref (for example the PR's target branch), without checking it out.
/// </summary>
public sealed class GitRefFileSource : IRepositoryFileSource
{
    private readonly string _gitRef;

    public GitRefFileSource(string gitRef)
    {
        _gitRef = gitRef;
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync()
    {
        var output = await GitCli.RunAsync("ls-tree", "-r", "--name-only", _gitRef);
        if (output is null) return [];

        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public Task<string?> ReadAsync(string path) => GitCli.RunAsync("show", $"{_gitRef}:{path}");
}

public sealed record ScanResult(int DependencyFiles, int Packages);

/// <summary>
/// Builds the knowledge graph from a repository's own dependency files, so analysis works
/// without a pre-populated graph. Each package version becomes a node and the repository
/// is linked to every node it consumes.
/// </summary>
public sealed class RepositoryScanner
{
    private readonly PrDiffAnalyzer _analyzer;
    private readonly IKnowledgeGraphService _graph;
    private readonly ILogger<RepositoryScanner> _logger;

    public RepositoryScanner(PrDiffAnalyzer analyzer, IKnowledgeGraphService graph, ILogger<RepositoryScanner> logger)
    {
        _analyzer = analyzer;
        _graph = graph;
        _logger = logger;
    }

    public async Task<ScanResult> ScanAsync(IRepositoryFileSource source, string repositoryId, string repositoryName)
    {
        var dependencyFiles = (await source.ListFilesAsync())
            .Where(PrDiffAnalyzer.IsDependencyFile)
            .ToList();

        var nodeIds = new HashSet<string>();

        foreach (var path in dependencyFiles)
        {
            var content = await source.ReadAsync(path);
            if (content is null) continue;

            IReadOnlyList<DependencyChange> found;
            try
            {
                // Files with a real parser are read whole; a lockfile lists every resolved package, including transitive ones
                found = LockfileParser.IsLockfile(path)
                    ? ToChanges(LockfileParser.Parse(path, content))
                    : ManifestParser.CanParse(path)
                        ? ToChanges(ManifestParser.Parse(path, content))
                        // Everything else reuses the diff parsers by presenting the whole file as one big addition
                        : _analyzer.AnalyzeDiff(path, AsAdditionDiff(content));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not parse {Path}; skipping", path);
                continue;
            }

            foreach (var dependency in found)
            {
                if (string.IsNullOrWhiteSpace(dependency.NewVersion)) continue;

                var id = NodeIds.For(dependency.Ecosystem, dependency.PackageName, dependency.NewVersion);
                if (!nodeIds.Add(id)) continue;

                // Keep richer metadata (owner, team, last update) if an imported snapshot already has the node
                if (await _graph.GetNodeAsync(id) is null)
                {
                    await _graph.AddNodeAsync(new DependencyNode
                    {
                        Id = id,
                        Name = dependency.PackageName,
                        Version = dependency.NewVersion,
                        Ecosystem = dependency.Ecosystem,
                        Repository = repositoryName
                    });
                }
            }
        }

        await _graph.IngestRepositoryAsync(new RepositoryInfo
        {
            Id = repositoryId,
            Name = repositoryName,
            DependencyNodeIds = nodeIds.ToList(),
            LastScanned = DateTimeOffset.UtcNow
        }, []);

        _logger.LogInformation("Scanned {Repo}: {Files} dependency files, {Packages} packages",
            repositoryName, dependencyFiles.Count, nodeIds.Count);

        return new ScanResult(dependencyFiles.Count, nodeIds.Count);
    }

    private static List<DependencyChange> ToChanges(IEnumerable<LockedPackage> packages)
        => packages
            .Select(p => new DependencyChange { PackageName = p.Name, Ecosystem = p.Ecosystem, ChangeType = ChangeType.Added, NewVersion = p.Version })
            .ToList();

    private static string AsAdditionDiff(string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Join('\n', lines.Select(line => "+" + line));
    }
}
