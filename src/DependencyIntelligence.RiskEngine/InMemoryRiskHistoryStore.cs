using System.Collections.Concurrent;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.RiskEngine;

/// <summary>
/// Keeps the most recent risk scores per dependency in process memory.
/// History is bounded per node and lost on restart; implement <see cref="IRiskHistoryStore"/>
/// over a database to retain it longer.
/// </summary>
public sealed class InMemoryRiskHistoryStore : IRiskHistoryStore
{
    private readonly ConcurrentDictionary<string, LinkedList<RiskScore>> _scores = new();
    private readonly int _maxPerNode;

    public InMemoryRiskHistoryStore(int maxPerNode = 100)
    {
        _maxPerNode = Math.Max(1, maxPerNode);
    }

    public void Append(RiskScore score)
    {
        var list = _scores.GetOrAdd(score.TargetNodeId, _ => new LinkedList<RiskScore>());
        lock (list)
        {
            list.AddFirst(score);
            while (list.Count > _maxPerNode)
                list.RemoveLast();
        }
    }

    public IReadOnlyList<RiskScore> GetRecent(string nodeId, int count)
    {
        if (count <= 0 || !_scores.TryGetValue(nodeId, out var list))
            return [];

        lock (list)
        {
            return list.Take(count).ToList();
        }
    }
}
