using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Core.Interfaces;

public interface IRolloutService
{
    Task<RolloutPlan> CreatePlanAsync(string nodeId, string targetVersion, RolloutStrategy? strategy = null);
    Task<RolloutPlan?> GetPlanAsync(string planId);
    Task<RolloutPlan> AdvanceWaveAsync(string planId);
    Task<RolloutPlan> RollbackWaveAsync(string planId, string reason);
    Task<IReadOnlyList<RolloutPlan>> GetActivePlansAsync();
    Task<RolloutValidation> ValidateWaveAsync(string planId, int waveOrder);
}
