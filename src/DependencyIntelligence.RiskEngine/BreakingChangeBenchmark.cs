using System.Text.Json;
using DependencyIntelligence.Core.Interfaces;

namespace DependencyIntelligence.RiskEngine.Evaluation;

/// <summary>
/// One upgrade with a ground-truth label gathered from real-world outcomes
/// (for example: did the upgrade break the build or tests, or does the changelog document breaking changes).
/// </summary>
public sealed class LabeledUpgrade
{
    public string Ecosystem { get; init; } = "";
    public string Package { get; init; } = "";
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public bool Breaking { get; init; }

    /// <summary>
    /// Where the label came from (issue, changelog, CI run). Keeps the dataset auditable.
    /// </summary>
    public string? Source { get; init; }
}

public sealed record ClassificationMetrics(int TruePositives, int FalsePositives, int TrueNegatives, int FalseNegatives)
{
    public int Total => TruePositives + FalsePositives + TrueNegatives + FalseNegatives;

    public double Precision => Ratio(TruePositives, TruePositives + FalsePositives);

    public double Recall => Ratio(TruePositives, TruePositives + FalseNegatives);

    public double F1 => Precision + Recall == 0 ? 0 : 2 * Precision * Recall / (Precision + Recall);

    public double Accuracy => Ratio(TruePositives + TrueNegatives, Total);

    private static double Ratio(int numerator, int denominator) => denominator == 0 ? 0 : (double)numerator / denominator;

    public static ClassificationMetrics From(IEnumerable<(bool Predicted, bool Actual)> outcomes)
    {
        int tp = 0, fp = 0, tn = 0, fn = 0;
        foreach (var (predicted, actual) in outcomes)
        {
            if (predicted && actual) tp++;
            else if (predicted) fp++;
            else if (actual) fn++;
            else tn++;
        }

        return new ClassificationMetrics(tp, fp, tn, fn);
    }
}

/// <summary>
/// Outcome of judging the public-API comparison and the version heuristic on the same covered rows.
/// </summary>
public sealed class ApiBenchmarkResult
{
    public required int Rows { get; init; }

    /// <summary>
    /// Rows the comparer could handle; everything below is computed on these only.
    /// </summary>
    public required int Covered { get; init; }

    public required ClassificationMetrics ApiSurface { get; init; }
    public required ClassificationMetrics VersionHeuristic { get; init; }

    /// <summary>
    /// Flags a row when either signal does. Shows what is gained by using both.
    /// </summary>
    public required ClassificationMetrics Combined { get; init; }
}

public sealed class BenchmarkResult
{
    public required ClassificationMetrics Overall { get; init; }
    public required IReadOnlyDictionary<string, ClassificationMetrics> ByEcosystem { get; init; }
    public required IReadOnlyList<LabeledUpgrade> FalsePositives { get; init; }
    public required IReadOnlyList<LabeledUpgrade> FalseNegatives { get; init; }

    /// <summary>
    /// Trivial predictors on the same data ("always breaking", "never breaking"). A predictor that does not clearly
    /// beat these is not adding information, so every result should be read next to them.
    /// </summary>
    public required IReadOnlyDictionary<string, ClassificationMetrics> Baselines { get; init; }
}

/// <summary>
/// Measures how well <see cref="IRiskEngineService.PredictBreakingChangeAsync"/> agrees with labeled real-world upgrades.
/// </summary>
public static class BreakingChangeBenchmark
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Scores the public-API comparison against the labels, next to the version heuristic on exactly the same rows.
    /// Rows the comparer cannot handle (other ecosystems, missing packages, no shared framework) are counted as
    /// not covered and excluded from both sides, so the two predictors are always judged on the same data.
    /// </summary>
    public static async Task<ApiBenchmarkResult> RunApiSurfaceAsync(
        IApiSurfaceComparer comparer, IRiskEngineService engine, IReadOnlyList<LabeledUpgrade> rows)
    {
        var covered = new List<(LabeledUpgrade Row, bool ApiPredicted, bool VersionPredicted)>();

        foreach (var row in rows)
        {
            var diff = await comparer.CompareAsync(row.Ecosystem, row.Package, row.From, row.To);
            if (diff is null) continue;

            var versionPredicted = await engine.PredictBreakingChangeAsync(row.Package, row.From, row.To);
            covered.Add((row, diff.IsBreaking, versionPredicted));
        }

        return new ApiBenchmarkResult
        {
            Rows = rows.Count,
            Covered = covered.Count,
            ApiSurface = ClassificationMetrics.From(covered.Select(c => (c.ApiPredicted, c.Row.Breaking))),
            VersionHeuristic = ClassificationMetrics.From(covered.Select(c => (c.VersionPredicted, c.Row.Breaking))),
            Combined = ClassificationMetrics.From(covered.Select(c => (c.ApiPredicted || c.VersionPredicted, c.Row.Breaking)))
        };
    }

    /// <summary>
    /// Parses one JSON object per line; blank lines are ignored.
    /// </summary>
    public static IReadOnlyList<LabeledUpgrade> ParseJsonLines(string text)
    {
        var rows = new List<LabeledUpgrade>();
        var lineNumber = 0;

        foreach (var line in text.Split('\n'))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                var row = JsonSerializer.Deserialize<LabeledUpgrade>(line, JsonOptions);
                if (row is not null) rows.Add(row);
            }
            catch (JsonException ex)
            {
                throw new FormatException($"Line {lineNumber} is not a valid labeled upgrade: {ex.Message}", ex);
            }
        }

        return rows;
    }

    public static async Task<BenchmarkResult> RunAsync(IRiskEngineService engine, IReadOnlyList<LabeledUpgrade> rows)
    {
        var outcomes = new List<(LabeledUpgrade Row, bool Predicted)>();
        foreach (var row in rows)
        {
            var predicted = await engine.PredictBreakingChangeAsync(row.Package, row.From, row.To);
            outcomes.Add((row, predicted));
        }

        return new BenchmarkResult
        {
            Overall = ClassificationMetrics.From(outcomes.Select(o => (o.Predicted, o.Row.Breaking))),
            ByEcosystem = outcomes
                .GroupBy(o => o.Row.Ecosystem, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => ClassificationMetrics.From(g.Select(o => (o.Predicted, o.Row.Breaking))),
                    StringComparer.OrdinalIgnoreCase),
            FalsePositives = outcomes.Where(o => o.Predicted && !o.Row.Breaking).Select(o => o.Row).ToList(),
            FalseNegatives = outcomes.Where(o => !o.Predicted && o.Row.Breaking).Select(o => o.Row).ToList(),
            Baselines = new Dictionary<string, ClassificationMetrics>
            {
                ["always breaking"] = ClassificationMetrics.From(rows.Select(r => (true, r.Breaking))),
                ["never breaking"] = ClassificationMetrics.From(rows.Select(r => (false, r.Breaking)))
            }
        };
    }
}
