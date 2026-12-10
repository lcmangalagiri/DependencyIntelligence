using System.Collections.Concurrent;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.Rollout;

/// <summary>
/// Rule-based rollout planning that coordinates a dependency upgrade across repositories.
/// Picks a strategy from the upgrade's risk and orders repositories into waves; plans are held in memory.
/// </summary>
public sealed class RolloutService : IRolloutService
{
    private readonly IKnowledgeGraphService _graph;
    private readonly IRiskEngineService _riskEngine;
    private readonly ConcurrentDictionary<string, RolloutPlan> _plans = new();
    private readonly IReadOnlyList<IWaveCheck> _checks;
    private readonly ILogger<RolloutService> _logger;

    /// <param name="waveChecks">
    /// Validation gates run by <see cref="ValidateWaveAsync"/>. When null or empty the built-in
    /// sequence, scope and risk-gate checks are used; pass your own to add CI or health signals.
    /// </param>
    public RolloutService(
        IKnowledgeGraphService graph,
        IRiskEngineService riskEngine,
        ILogger<RolloutService> logger,
        IEnumerable<IWaveCheck>? waveChecks = null)
    {
        _graph = graph;
        _riskEngine = riskEngine;
        _logger = logger;

        var custom = waveChecks?.ToList();
        _checks = custom is { Count: > 0 }
            ? custom
            : new List<IWaveCheck> { new WaveSequenceCheck(), new WaveScopeCheck(graph), new WaveRiskGateCheck(riskEngine) };
    }

    public async Task<RolloutPlan> CreatePlanAsync(string nodeId, string targetVersion, RolloutStrategy? strategy = null)
    {
        var node = await _graph.GetNodeAsync(nodeId);
        var repos = await _graph.GetAffectedRepositoriesAsync(nodeId);
        var risk = await _riskEngine.ComputeRiskAsync(nodeId, targetVersion);

        // Auto-select strategy based on risk
        var selectedStrategy = strategy ?? SelectStrategy(risk);

        // Build waves ordered by dependency depth and risk
        var waves = await BuildWavesAsync(repos, selectedStrategy);

        var plan = new RolloutPlan
        {
            Id = $"plan-{nodeId}-{targetVersion}-{DateTimeOffset.UtcNow.Ticks}",
            DependencyNodeId = nodeId,
            TargetVersion = targetVersion,
            Strategy = selectedStrategy,
            RiskAtPlanning = risk.Level,
            Status = RolloutStatus.Planned,
            Waves = waves
        };

        _plans[plan.Id] = plan;
        _logger.LogInformation(
            "Created rollout plan {PlanId}: {Strategy} strategy, {WaveCount} waves",
            plan.Id, plan.Strategy, plan.Waves.Count);

        return plan;
    }

    public Task<RolloutPlan?> GetPlanAsync(string planId)
    {
        _plans.TryGetValue(planId, out var plan);
        return Task.FromResult(plan);
    }

    public Task<RolloutPlan> AdvanceWaveAsync(string planId)
    {
        if (!_plans.TryGetValue(planId, out var plan))
            throw new InvalidOperationException($"Plan {planId} not found");

        var currentWave = plan.Waves.FirstOrDefault(w => w.Status == RolloutStatus.InProgress);
        if (currentWave is not null)
        {
            currentWave.Status = RolloutStatus.Completed;
        }

        var nextWave = plan.Waves.FirstOrDefault(w => w.Status == RolloutStatus.Planned);
        if (nextWave is not null)
        {
            nextWave.Status = RolloutStatus.InProgress;
            plan.Status = RolloutStatus.InProgress;
        }
        else
        {
            plan.Status = RolloutStatus.Completed;
            plan.CompletedAt = DateTimeOffset.UtcNow;
        }

        _logger.LogInformation("Advanced plan {PlanId} - status: {Status}", planId, plan.Status);
        return Task.FromResult(plan);
    }

    public Task<RolloutPlan> RollbackWaveAsync(string planId, string reason)
    {
        if (!_plans.TryGetValue(planId, out var plan))
            throw new InvalidOperationException($"Plan {planId} not found");

        var activeWave = plan.Waves.FirstOrDefault(w => w.Status == RolloutStatus.InProgress);
        if (activeWave is not null)
        {
            activeWave.Status = RolloutStatus.RolledBack;
        }

        plan.Status = RolloutStatus.RolledBack;
        _logger.LogWarning("Rolled back plan {PlanId}: {Reason}", planId, reason);
        return Task.FromResult(plan);
    }

    public Task<IReadOnlyList<RolloutPlan>> GetActivePlansAsync()
    {
        var active = _plans.Values
            .Where(p => p.Status is RolloutStatus.Planned or RolloutStatus.InProgress or RolloutStatus.Validating)
            .ToList();
        return Task.FromResult<IReadOnlyList<RolloutPlan>>(active);
    }

    public async Task<RolloutValidation> ValidateWaveAsync(string planId, int waveOrder)
    {
        if (!_plans.TryGetValue(planId, out var plan))
            throw new InvalidOperationException($"Plan {planId} not found");

        var wave = plan.Waves.FirstOrDefault(w => w.Order == waveOrder)
            ?? throw new InvalidOperationException($"Wave {waveOrder} not found in plan {planId}");

        var results = new List<RolloutValidation>();
        foreach (var check in _checks)
        {
            try
            {
                results.Add(await check.RunAsync(plan, wave));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Wave check {Check} failed to run for plan {PlanId} wave {Wave}", check.Name, planId, waveOrder);
                results.Add(new RolloutValidation
                {
                    Name = check.Name,
                    Type = "Error",
                    Passed = false,
                    Details = $"Check could not run: {ex.Message}"
                });
            }
        }

        // Re-validation replaces earlier results from the same checks instead of piling up duplicates
        wave.Validations.RemoveAll(existing => results.Any(r => r.Name == existing.Name));
        wave.Validations.AddRange(results);

        var failed = results.Where(r => !r.Passed).ToList();
        var aggregate = new RolloutValidation
        {
            Name = $"Wave {waveOrder} Validation",
            Type = "Aggregate",
            Passed = failed.Count == 0,
            Details = failed.Count == 0
                ? $"All {results.Count} checks passed"
                : string.Join("; ", failed.Select(f => $"{f.Name}: {f.Details}"))
        };

        _logger.LogInformation("Validated plan {PlanId} wave {Wave}: {Passed}/{Total} checks passed",
            planId, waveOrder, results.Count - failed.Count, results.Count);

        return aggregate;
    }

    private async Task<List<RolloutWave>> BuildWavesAsync(
        IReadOnlyList<RepositoryInfo> repos, RolloutStrategy strategy)
    {
        var waves = new List<RolloutWave>();

        if (repos.Count == 0) return waves;

        switch (strategy)
        {
            case RolloutStrategy.RiskBased:
                // Group repos by risk: low-risk first (leaf repos), then higher-risk (core repos)
                var leafRepos = new List<string>();
                var coreRepos = new List<string>();

                foreach (var repo in repos)
                {
                    var deps = await _graph.GetDependentsAsync(repo.Id);
                    if (deps.Count < 3)
                        leafRepos.Add(repo.Id);
                    else
                        coreRepos.Add(repo.Id);
                }

                if (leafRepos.Count > 0)
                    waves.Add(new RolloutWave { Order = 1, Name = "Leaf repositories (low-risk)", RepositoryIds = leafRepos, Status = RolloutStatus.Planned });
                if (coreRepos.Count > 0)
                    waves.Add(new RolloutWave { Order = 2, Name = "Core repositories (higher-risk)", RepositoryIds = coreRepos, Status = RolloutStatus.Planned, Prerequisites = leafRepos.Take(1).ToList() });
                break;

            case RolloutStrategy.Canary:
                // Single canary repo first, then remainder
                var canary = repos.OrderBy(r => r.DependencyNodeIds.Count).First();
                waves.Add(new RolloutWave { Order = 1, Name = "Canary", RepositoryIds = [canary.Id], Status = RolloutStatus.Planned });
                waves.Add(new RolloutWave { Order = 2, Name = "Full rollout", RepositoryIds = repos.Where(r => r.Id != canary.Id).Select(r => r.Id).ToList(), Status = RolloutStatus.Planned, Prerequisites = [canary.Id] });
                break;

            case RolloutStrategy.Parallel:
                waves.Add(new RolloutWave { Order = 1, Name = "All repositories (parallel)", RepositoryIds = repos.Select(r => r.Id).ToList(), Status = RolloutStatus.Planned });
                break;

            default: // Sequential
                int order = 1;
                foreach (var batch in repos.Chunk(Math.Max(1, repos.Count / 3)))
                {
                    waves.Add(new RolloutWave { Order = order, Name = $"Batch {order}", RepositoryIds = batch.Select(r => r.Id).ToList(), Status = RolloutStatus.Planned });
                    order++;
                }
                break;
        }

        return waves;
    }

    private static RolloutStrategy SelectStrategy(RiskScore risk) => risk.Level switch
    {
        RiskLevel.Critical => RolloutStrategy.Canary,
        RiskLevel.High => RolloutStrategy.RiskBased,
        RiskLevel.Medium => RolloutStrategy.Sequential,
        _ => RolloutStrategy.Parallel
    };
}
