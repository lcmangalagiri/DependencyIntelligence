using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.RiskEngine.ApiSurface;
using FluentAssertions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class CachedApiSurfaceComparerTests
{
    private sealed class StubComparer(Func<Task<ApiSurfaceDiff?>> answer) : IApiSurfaceComparer
    {
        public Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion) => answer();
    }

    [Fact]
    public async Task SuccessfulComparisons_AreReused()
    {
        var created = 0;
        var sut = new CachedApiSurfaceComparer(() =>
        {
            created++;
            return new StubComparer(() => Task.FromResult<ApiSurfaceDiff?>(new ApiSurfaceDiff { Framework = "net8.0" }));
        });

        var first = await sut.CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0");
        var second = await sut.CompareAsync("nuget", "lib", "1.0.0", "2.0.0");
        await sut.CompareAsync("NuGet", "Lib", "1.0.0", "3.0.0");

        second.Should().BeSameAs(first);
        created.Should().Be(2);
    }

    [Fact]
    public async Task FailedComparisons_AreTriedAgain()
    {
        var answers = new Queue<ApiSurfaceDiff?>([null, new ApiSurfaceDiff { Framework = "net8.0" }]);
        var sut = new CachedApiSurfaceComparer(() => new StubComparer(() => Task.FromResult(answers.Dequeue())));

        (await sut.CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0")).Should().BeNull();
        (await sut.CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0")).Should().NotBeNull();
    }

    [Fact]
    public async Task SlowComparisons_TimeOut()
    {
        var never = new TaskCompletionSource<ApiSurfaceDiff?>();
        var sut = new CachedApiSurfaceComparer(() => new StubComparer(() => never.Task), timeout: TimeSpan.FromMilliseconds(20));

        var act = () => sut.CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0");

        await act.Should().ThrowAsync<TimeoutException>();
    }
}
