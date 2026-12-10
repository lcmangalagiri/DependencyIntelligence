using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.Core.Interfaces;

/// <summary>
/// Stores risk scores computed over time so trends can be queried per dependency.
/// </summary>
public interface IRiskHistoryStore
{
    void Append(RiskScore score);

    /// <summary>
    /// Most recent scores for a node, newest first.
    /// </summary>
    IReadOnlyList<RiskScore> GetRecent(string nodeId, int count);
}
