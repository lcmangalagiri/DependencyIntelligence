using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Core.Interfaces;

public interface IRiskEngineService
{
    Task<RiskScore> ComputeRiskAsync(string nodeId, string targetVersion);
    Task<ImpactAnalysis> AnalyzeImpactAsync(string nodeId, string fromVersion, string toVersion);
    Task<IReadOnlyList<RiskScore>> GetHistoricalRiskAsync(string nodeId, int count = 10);
    Task<bool> PredictBreakingChangeAsync(string nodeId, string fromVersion, string toVersion);
}
