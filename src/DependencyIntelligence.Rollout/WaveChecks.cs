using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Rollout;

/// <summary>
/// Checks that the wave is the one currently being rolled out and that every earlier wave has finished.
/// </summary>
public sealed class WaveSequenceCheck : IWaveCheck
{
    public string Name => "Wave sequence";

    public Task<RolloutValidation> RunAsync(RolloutPlan plan, RolloutWave wave)
    {
        string? failure = null;

        if (wave.Status is not (RolloutStatus.InProgress or RolloutStatus.Validating or RolloutStatus.Completed))
        {
            failure = $"Wave {wave.Order} is {wave.Status}; only an active or completed wave can be validated";
        }
        else if (wave.Status != RolloutStatus.Completed)
        {
            var unfinished = plan.Waves
                .Where(w => w.Order < wave.Order && w.Status != RolloutStatus.Completed)
                .Select(w => $"{w.Order} ({w.Status})")
                .ToList();

            if (unfinished.Count > 0)
                failure = $"Earlier waves are not completed: {string.Join(", ", unfinished)}";
        }

        return Task.FromResult(Result(failure, $"Wave {wave.Order} is {wave.Status} and follows completed waves"));
    }

    private RolloutValidation Result(string? failure, string success) => new()
    {
        Name = Name,
        Type = "Sequence",
        Passed = failure is null,
        Details = failure ?? success
    };
}

/// <summary>
/// Checks that the repositories in the wave still consume the dependency according to the graph,
/// catching plans that went stale after a repository was re-scanned or changed.
/// </summary>
public sealed class WaveScopeCheck : IWaveCheck
{
    private readonly IKnowledgeGraphService _graph;

    public WaveScopeCheck(IKnowledgeGraphService graph)
    {
        _graph = graph;
    }

    public string Name => "Wave scope";

    public async Task<RolloutValidation> RunAsync(RolloutPlan plan, RolloutWave wave)
    {
        if (wave.RepositoryIds.Count == 0)
            return Build(false, $"Wave {wave.Order} contains no repositories");

        var affected = await _graph.GetAffectedRepositoriesAsync(plan.DependencyNodeId);
        var affectedIds = affected.Select(r => r.Id).ToHashSet();
        var stale = wave.RepositoryIds.Where(id => !affectedIds.Contains(id)).ToList();

        return stale.Count == 0
            ? Build(true, $"All {wave.RepositoryIds.Count} repositories still consume {plan.DependencyNodeId}")
            : Build(false, $"Repositories no longer consume {plan.DependencyNodeId} per the graph: {string.Join(", ", stale)}");
    }

    private RolloutValidation Build(bool passed, string details) => new()
    {
        Name = Name,
        Type = "Scope",
        Passed = passed,
        Details = details
    };
}

/// <summary>
/// Re-scores the upgrade and fails the wave if risk has escalated since the plan was created
/// (for example because a vulnerability was disclosed or the blast radius grew).
/// </summary>
public sealed class WaveRiskGateCheck : IWaveCheck
{
    private readonly IRiskEngineService _riskEngine;

    public WaveRiskGateCheck(IRiskEngineService riskEngine)
    {
        _riskEngine = riskEngine;
    }

    public string Name => "Risk gate";

    public async Task<RolloutValidation> RunAsync(RolloutPlan plan, RolloutWave wave)
    {
        var current = await _riskEngine.ComputeRiskAsync(plan.DependencyNodeId, plan.TargetVersion);

        if (plan.RiskAtPlanning is { } planned && current.Level > planned)
        {
            return Build(false, $"Risk escalated from {planned} to {current.Level} since the plan was created ({current.OverallScore:P0})");
        }

        return Build(true, plan.RiskAtPlanning is { } baseline
            ? $"Risk is {current.Level}, no higher than {baseline} at planning"
            : $"Risk is {current.Level} ({current.OverallScore:P0}); no baseline recorded at planning");
    }

    private RolloutValidation Build(bool passed, string details) => new()
    {
        Name = Name,
        Type = "Risk",
        Passed = passed,
        Details = details
    };
}
