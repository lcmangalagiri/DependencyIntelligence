using DependencyIntelligence.KnowledgeGraph;

namespace DependencyIntelligence.Api;

/// <summary>
/// Persists the knowledge graph to a JSON snapshot every 30 seconds when it has changed,
/// and once more on shutdown so a clean stop never loses data.
/// </summary>
public sealed class GraphSnapshotSaver : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly KnowledgeGraphService _graph;
    private readonly string _path;
    private readonly ILogger<GraphSnapshotSaver> _logger;
    private long _savedVersion = -1;

    public GraphSnapshotSaver(KnowledgeGraphService graph, IConfiguration configuration, ILogger<GraphSnapshotSaver> logger)
    {
        _graph = graph;
        _logger = logger;
        _path = configuration["DependencyIntelligence:GraphStoragePath"]
            ?? throw new InvalidOperationException("DependencyIntelligence:GraphStoragePath is not configured");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Treat whatever was loaded at startup as already saved
        _savedVersion = _graph.Version;

        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await SaveIfChangedAsync(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            // Shutting down; final save happens in StopAsync
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await SaveIfChangedAsync(cancellationToken);
    }

    private async Task SaveIfChangedAsync(CancellationToken cancellationToken)
    {
        var version = _graph.Version;
        if (version == _savedVersion) return;

        try
        {
            await JsonGraphSnapshotStore.SaveAsync(_path, _graph.ExportSnapshot(), cancellationToken);
            _savedVersion = version;
            _logger.LogInformation("Saved graph snapshot to {Path}", _path);
        }
        catch (Exception ex)
        {
            // Keep serving; the next tick retries because _savedVersion was not advanced
            _logger.LogError(ex, "Failed to save graph snapshot to {Path}", _path);
        }
    }
}
