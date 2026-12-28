namespace DependencyIntelligence.Core.Models;

/// <summary>
/// Represents a package/component node in the dependency knowledge graph.
/// </summary>
public sealed class DependencyNode
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string? Ecosystem { get; init; } // NuGet, npm, Maven, etc.
    public string? Repository { get; init; }
    public string? Owner { get; init; }
    public string? Team { get; init; }
    public int ConsumerCount { get; set; }
    public DateTimeOffset? LastUpdated { get; set; }
    public RiskScore? LatestRiskScore { get; set; }
    public Dictionary<string, string> Metadata { get; init; } = new();
}

/// <summary>
/// Represents a directional dependency edge between two nodes.
/// </summary>
public sealed class DependencyEdge
{
    public required string Id { get; init; }
    public required string SourceNodeId { get; init; }
    public required string TargetNodeId { get; init; }
    public required DependencyType Type { get; init; }
    public string? VersionConstraint { get; init; }
    public bool IsTransitive { get; init; }
    public int Depth { get; init; }
    public DateTimeOffset DiscoveredAt { get; init; } = DateTimeOffset.UtcNow;
}

public enum DependencyType
{
    Direct,
    Transitive,
    DevOnly,
    Peer,
    Optional,
    BuildTool
}

/// <summary>
/// Represents a repository consuming dependencies.
/// </summary>
public sealed class RepositoryInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Team { get; init; }
    public string? Organization { get; init; }
    public string? BuildPipeline { get; init; }
    public List<string> DependencyNodeIds { get; init; } = [];
    public DateTimeOffset LastScanned { get; set; }
}

/// <summary>
/// Risk score computed by the RiskEngine for a dependency or upgrade.
/// </summary>
public sealed class RiskScore
{
    public required string Id { get; init; }
    public required string TargetNodeId { get; init; }
    public double OverallScore { get; init; } // 0.0 (safe) to 1.0 (critical)
    public RiskLevel Level { get; init; }
    public double BreakingChangeRisk { get; init; }
    public double SecurityRisk { get; init; }
    public double StabilityRisk { get; init; }
    public double ComplexityRisk { get; init; }
    public double BlastRadius { get; init; } // % of repos impacted
    public List<string> AdvisoryIds { get; init; } = [];

    /// <summary>
    /// Lowest version above the target that clears every known advisory, when the advisory data names one.
    /// </summary>
    public string? SuggestedMinimumVersion { get; init; }

    /// <summary>
    /// True when the target version has a higher major version than the current one (the version-number signal).
    /// </summary>
    public bool MajorVersionBump { get; init; }

    /// <summary>
    /// What comparing the public API of the two versions found: true when members were removed or changed,
    /// false when none were, null when the comparison was not possible.
    /// </summary>
    public bool? ApiBreaking { get; init; }
    public List<string> RiskFactors { get; init; } = [];

    /// <summary>
    /// The weights <see cref="OverallScore"/> was computed with. The overall score is the weighted sum of the component
    /// risks, unless known vulnerabilities raised it to a minimum (<see cref="RiskFactors"/> says so when they did).
    /// </summary>
    public RiskWeights? Weights { get; init; }
    public DateTimeOffset ComputedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Share of each component risk in the overall score. The values sum to 1.
/// </summary>
public sealed class RiskWeights
{
    public double BreakingChange { get; init; }
    public double Security { get; init; }
    public double Stability { get; init; }
    public double Complexity { get; init; }
    public double BlastRadius { get; init; }
}

public enum RiskLevel
{
    Low,
    Medium,
    High,
    Critical
}

/// <summary>
/// Impact analysis result showing blast radius of a dependency change.
/// </summary>
public sealed class ImpactAnalysis
{
    public required string DependencyNodeId { get; init; }
    public required string FromVersion { get; init; }
    public required string ToVersion { get; init; }
    public int DirectConsumers { get; set; }
    public int TransitiveConsumers { get; set; }
    public List<string> AffectedRepositories { get; init; } = [];
    public List<string> AffectedTeams { get; init; } = [];
    public List<string> AffectedPipelines { get; init; } = [];
    public RiskScore? AggregateRisk { get; set; }
    public DateTimeOffset AnalyzedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Rollout plan for a coordinated dependency upgrade across repos.
/// </summary>
public sealed class RolloutPlan
{
    public required string Id { get; init; }
    public required string DependencyNodeId { get; init; }
    public required string TargetVersion { get; init; }
    public RolloutStrategy Strategy { get; init; }
    public RiskLevel? RiskAtPlanning { get; init; }
    public RolloutStatus Status { get; set; }
    public List<RolloutWave> Waves { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class RolloutWave
{
    public int Order { get; init; }
    public string? Name { get; init; }
    public List<string> RepositoryIds { get; init; } = [];
    public RolloutStatus Status { get; set; }
    public List<string> Prerequisites { get; init; } = [];
    public List<RolloutValidation> Validations { get; init; } = [];
}

public sealed class RolloutValidation
{
    public required string Name { get; init; }
    public required string Type { get; init; } // Build, Test, Integration, Canary
    public bool Passed { get; set; }
    public string? Details { get; set; }
}

public enum RolloutStrategy
{
    Sequential,
    Parallel,
    Canary,
    RiskBased // Low-risk repos first, then higher-risk
}

public enum RolloutStatus
{
    Planned,
    InProgress,
    Validating,
    Completed,
    RolledBack,
    Failed
}

/// <summary>
/// Duplicate/redundant dependency detection result.
/// </summary>
public sealed class DuplicateDependencyInfo
{
    public required string PackageName { get; init; }
    public List<string> Versions { get; init; } = [];
    public List<string> AffectedRepositories { get; init; } = [];
    public string? RecommendedVersion { get; init; }
    public string? ConsolidationStrategy { get; init; }
}

/// <summary>
/// Complexity analysis for a dependency chain.
/// </summary>
public sealed class ComplexityAnalysis
{
    public required string RepositoryId { get; init; }
    public int MaxDepth { get; init; }
    public int TotalNodes { get; init; }
    public int TotalEdges { get; init; }
    public double CyclomaticComplexity { get; init; }
    public List<string> HighRiskChains { get; init; } = [];
    public List<string> SimplificationRecommendations { get; init; } = [];
}

// ═══════════════════════════════════════════════════════════
// Vulnerability / OSV Models
// ═══════════════════════════════════════════════════════════

/// <summary>
/// Aggregated vulnerability report for a package version.
/// </summary>
public sealed class VulnerabilityReport
{
    public required string PackageName { get; init; }
    public required string Version { get; init; }
    public required string Ecosystem { get; init; }
    public List<VulnerabilityEntry> Vulnerabilities { get; init; } = [];

    /// <summary>
    /// False when the lookup could not be performed (unsupported ecosystem, network failure, API error).
    /// An empty report with <c>DataAvailable == false</c> means "unknown", not "no vulnerabilities".
    /// </summary>
    public bool DataAvailable { get; set; } = true;
    public string? Notice { get; set; }
    public int CriticalCount => Vulnerabilities.Count(v => v.Severity == VulnerabilitySeverity.Critical);
    public int HighCount => Vulnerabilities.Count(v => v.Severity == VulnerabilitySeverity.High);
    public int MediumCount => Vulnerabilities.Count(v => v.Severity == VulnerabilitySeverity.Medium);
    public int LowCount => Vulnerabilities.Count(v => v.Severity == VulnerabilitySeverity.Low);
    public bool HasKnownVulnerabilities => Vulnerabilities.Count > 0;
    public DateTimeOffset QueriedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A single vulnerability advisory from OSV/NVD/GHSA.
/// </summary>
public sealed class VulnerabilityEntry
{
    public required string Id { get; init; } // e.g., "GHSA-xxxx" or "CVE-2024-xxxx"
    public string? Summary { get; init; }
    public VulnerabilitySeverity Severity { get; init; }
    public double? CvssScore { get; init; }
    public string? FixedVersion { get; init; }

    /// <summary>
    /// Every release the advisory lists as fixed (one per affected branch, e.g. 1.5.2 and 2.3.1).
    /// </summary>
    public List<string> FixedVersions { get; init; } = [];
    public List<string> Aliases { get; init; } = []; // CVE IDs, GHSA IDs
    public DateTimeOffset? Published { get; init; }
    public string? DatabaseUrl { get; init; }
}

public enum VulnerabilitySeverity
{
    Unknown,
    Low,
    Medium,
    High,
    Critical
}
