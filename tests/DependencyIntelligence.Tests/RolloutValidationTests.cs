using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.Rollout;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class RolloutValidationTests
{
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);
    private readonly RiskEngineService _risk;

    public RolloutValidationTests()
    {
        _risk = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);
    }

    private sealed class StubCheck(bool passes, bool throws = false) : IWaveCheck
    {
        public string Name => "Stub";

        public Task<RolloutValidation> RunAsync(RolloutPlan plan, RolloutWave wave)
        {
            if (throws) throw new InvalidOperationException("boom");

            return Task.FromResult(new RolloutValidation
            {
                Name = Name, Type = "Test", Passed = passes, Details = passes ? "ok" : "stub failure"
            });
        }
    }

    private RolloutService CreateService(IEnumerable<IWaveCheck>? checks = null)
        => new(_graph, _risk, NullLogger<RolloutService>.Instance, checks);

    private async Task SeedAsync(int repoCount)
    {
        await _graph.AddNodeAsync(new DependencyNode
        {
            Id = "lib", Name = "lib", Version = "1.0.0", Ecosystem = "NuGet", LastUpdated = DateTimeOffset.UtcNow
        });

        for (var i = 0; i < repoCount; i++)
        {
            await _graph.IngestRepositoryAsync(
                new RepositoryInfo { Id = $"r{i}", Name = $"Repo{i}", DependencyNodeIds = ["lib"] }, []);
        }
    }

    [Fact]
    public async Task Validate_WaveThatHasNotStarted_Fails()
    {
        await SeedAsync(3);
        var sut = CreateService();
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Sequential);

        var result = await sut.ValidateWaveAsync(plan.Id, 1);

        result.Passed.Should().BeFalse();
        result.Details.Should().Contain("Wave sequence");
    }

    [Fact]
    public async Task Validate_ActiveFirstWave_PassesAllBuiltInChecks()
    {
        await SeedAsync(3);
        var sut = CreateService();
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Sequential);
        await sut.AdvanceWaveAsync(plan.Id);

        var result = await sut.ValidateWaveAsync(plan.Id, 1);

        result.Passed.Should().BeTrue(result.Details);
        plan.Waves.First(w => w.Order == 1).Validations.Should().HaveCount(3);
    }

    [Fact]
    public async Task Validate_LaterWaveBeforeEarlierOnesFinish_Fails()
    {
        await SeedAsync(3);
        var sut = CreateService();
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Sequential);
        await sut.AdvanceWaveAsync(plan.Id);

        var result = await sut.ValidateWaveAsync(plan.Id, 2);

        result.Passed.Should().BeFalse();
    }

    [Fact]
    public async Task Validate_Twice_ReplacesEarlierResultsInsteadOfDuplicating()
    {
        await SeedAsync(3);
        var sut = CreateService();
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Sequential);
        await sut.AdvanceWaveAsync(plan.Id);

        await sut.ValidateWaveAsync(plan.Id, 1);
        await sut.ValidateWaveAsync(plan.Id, 1);

        plan.Waves.First(w => w.Order == 1).Validations.Should().HaveCount(3);
    }

    [Fact]
    public async Task Validate_RepositoryThatDroppedTheDependency_FailsScopeCheck()
    {
        await SeedAsync(3);
        var sut = CreateService();
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Parallel);
        await sut.AdvanceWaveAsync(plan.Id);

        // r0 is re-scanned after the plan was created and no longer uses the library
        await _graph.IngestRepositoryAsync(new RepositoryInfo { Id = "r0", Name = "Repo0", DependencyNodeIds = [] }, []);

        var result = await sut.ValidateWaveAsync(plan.Id, 1);

        result.Passed.Should().BeFalse();
        result.Details.Should().Contain("Wave scope").And.Contain("r0");
    }

    [Fact]
    public async Task Validate_RiskEscalatedSincePlanning_FailsRiskGate()
    {
        await SeedAsync(1);
        var sut = CreateService();
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Parallel);
        plan.RiskAtPlanning.Should().Be(RiskLevel.Low);
        await sut.AdvanceWaveAsync(plan.Id);

        // The library gains many consumers after planning, widening fan-in and blast radius
        for (var i = 0; i < 60; i++)
        {
            await _graph.AddEdgeAsync(new DependencyEdge
            {
                Id = $"edge-{i}", SourceNodeId = $"consumer-{i}", TargetNodeId = "lib", Type = DependencyType.Direct
            });
            await _graph.IngestRepositoryAsync(
                new RepositoryInfo { Id = $"extra-{i}", Name = $"Extra{i}", DependencyNodeIds = [$"consumer-{i}"] }, []);
        }

        var result = await sut.ValidateWaveAsync(plan.Id, 1);

        result.Passed.Should().BeFalse();
        result.Details.Should().Contain("Risk gate").And.Contain("escalated");
    }

    [Fact]
    public async Task Validate_CustomChecks_ReplaceTheBuiltIns()
    {
        await SeedAsync(1);
        var sut = CreateService([new StubCheck(passes: false)]);
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Parallel);

        var result = await sut.ValidateWaveAsync(plan.Id, 1);

        result.Passed.Should().BeFalse();
        result.Details.Should().Contain("stub failure");
        plan.Waves.Single().Validations.Should().ContainSingle(v => v.Name == "Stub");
    }

    [Fact]
    public async Task Validate_CheckThatThrows_IsRecordedAsFailure()
    {
        await SeedAsync(1);
        var sut = CreateService([new StubCheck(passes: true, throws: true)]);
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Parallel);

        var result = await sut.ValidateWaveAsync(plan.Id, 1);

        result.Passed.Should().BeFalse();
        result.Details.Should().Contain("could not run");
    }

    [Fact]
    public async Task Validate_UnknownWave_Throws()
    {
        await SeedAsync(1);
        var sut = CreateService();
        var plan = await sut.CreatePlanAsync("lib", "1.0.1", RolloutStrategy.Parallel);

        var act = () => sut.ValidateWaveAsync(plan.Id, 99);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
