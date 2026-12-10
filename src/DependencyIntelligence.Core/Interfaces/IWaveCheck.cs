using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Core.Interfaces;

/// <summary>
/// A single validation gate evaluated against a rollout wave.
/// Implement this to plug in external signals such as CI results or health probes.
/// </summary>
public interface IWaveCheck
{
    string Name { get; }

    Task<RolloutValidation> RunAsync(RolloutPlan plan, RolloutWave wave);
}
