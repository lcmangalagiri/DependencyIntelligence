namespace DependencyIntelligence.RiskEngine;

/// <summary>
/// Weights for the overall risk score. Bound from the "DependencyIntelligence:RiskEngine" configuration
/// section (API) or the "riskEngine" section of .dependency-intelligence.json (PR agent).
/// Only the proportions matter: weights are normalized to sum to 1, so 3/2/1/1/2 behaves like the defaults.
/// </summary>
public sealed class RiskEngineOptions
{
    public double BreakingChangeWeight { get; set; } = 0.3;
    public double SecurityWeight { get; set; } = 0.2;
    public double StabilityWeight { get; set; } = 0.15;
    public double ComplexityWeight { get; set; } = 0.15;
    public double BlastRadiusWeight { get; set; } = 0.2;

    /// <summary>
    /// Returns the weights scaled to sum to 1. Negative values count as 0, and if every weight is
    /// zero or negative the defaults are used, so a bad config can never produce NaN scores.
    /// </summary>
    public RiskEngineOptions Normalized()
    {
        var breaking = Math.Max(0, BreakingChangeWeight);
        var security = Math.Max(0, SecurityWeight);
        var stability = Math.Max(0, StabilityWeight);
        var complexity = Math.Max(0, ComplexityWeight);
        var blast = Math.Max(0, BlastRadiusWeight);

        var total = breaking + security + stability + complexity + blast;
        if (total <= 0 || double.IsNaN(total) || double.IsInfinity(total))
            return new RiskEngineOptions();

        return new RiskEngineOptions
        {
            BreakingChangeWeight = breaking / total,
            SecurityWeight = security / total,
            StabilityWeight = stability / total,
            ComplexityWeight = complexity / total,
            BlastRadiusWeight = blast / total
        };
    }
}
