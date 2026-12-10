using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.RiskEngine.Evaluation;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class BreakingChangeBenchmarkTests
{
    [Fact]
    public void Metrics_ComputeFromConfusionMatrix()
    {
        var metrics = ClassificationMetrics.From(
        [
            (true, true), (true, true), (true, false), (false, true), (false, false)
        ]);

        metrics.TruePositives.Should().Be(2);
        metrics.FalsePositives.Should().Be(1);
        metrics.FalseNegatives.Should().Be(1);
        metrics.TrueNegatives.Should().Be(1);
        metrics.Precision.Should().BeApproximately(2.0 / 3, 1e-9);
        metrics.Recall.Should().BeApproximately(2.0 / 3, 1e-9);
        metrics.F1.Should().BeApproximately(2.0 / 3, 1e-9);
        metrics.Accuracy.Should().BeApproximately(3.0 / 5, 1e-9);
    }

    [Fact]
    public void Metrics_WithNoPositives_DoNotDivideByZero()
    {
        var metrics = ClassificationMetrics.From([(false, false)]);

        metrics.Precision.Should().Be(0);
        metrics.Recall.Should().Be(0);
        metrics.F1.Should().Be(0);
        metrics.Accuracy.Should().Be(1);
    }

    [Fact]
    public void ParseJsonLines_ReadsRowsAndIgnoresBlankLines()
    {
        const string text = """
            {"ecosystem":"npm","package":"a","from":"1.0.0","to":"2.0.0","breaking":true,"source":"https://example.test"}

            {"Ecosystem":"NuGet","Package":"b","From":"1.0.0","To":"1.0.1","Breaking":false}
            """;

        var rows = BreakingChangeBenchmark.ParseJsonLines(text);

        rows.Should().HaveCount(2);
        rows[0].Breaking.Should().BeTrue();
        rows[0].Source.Should().Be("https://example.test");
        rows[1].Ecosystem.Should().Be("NuGet");
    }

    [Fact]
    public void ParseJsonLines_InvalidLine_ReportsLineNumber()
    {
        var act = () => BreakingChangeBenchmark.ParseJsonLines("{\"package\":\"ok\"}\nnot json");

        act.Should().Throw<FormatException>().WithMessage("Line 2*");
    }

    [Fact]
    public async Task Run_ComparesPredictionsToLabels_AndListsMisses()
    {
        var engine = new RiskEngineService(
            new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance),
            NullLogger<RiskEngineService>.Instance);

        var rows = new[]
        {
            new LabeledUpgrade { Ecosystem = "npm", Package = "tp", From = "1.0.0", To = "2.0.0", Breaking = true },
            new LabeledUpgrade { Ecosystem = "npm", Package = "tn", From = "1.0.0", To = "1.0.1", Breaking = false },
            new LabeledUpgrade { Ecosystem = "npm", Package = "fn", From = "1.2.0", To = "1.3.0", Breaking = true },
            new LabeledUpgrade { Ecosystem = "NuGet", Package = "fp", From = "1.0", To = "2.0", Breaking = false },
        };

        var result = await BreakingChangeBenchmark.RunAsync(engine, rows);

        result.Overall.TruePositives.Should().Be(1);
        result.Overall.TrueNegatives.Should().Be(1);
        result.Overall.FalseNegatives.Should().Be(1);
        result.Overall.FalsePositives.Should().Be(1);
        result.FalseNegatives.Should().ContainSingle(r => r.Package == "fn");
        result.FalsePositives.Should().ContainSingle(r => r.Package == "fp");
        result.ByEcosystem["npm"].Total.Should().Be(3);
        result.ByEcosystem["NuGet"].Total.Should().Be(1);
    }
}
