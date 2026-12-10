using System.Net;
using System.Text;
using DependencyIntelligence.DatasetBuilder;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.RiskEngine.Evaluation;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class DatasetBuilderTests
{
    [Theory]
    [InlineData("Bump Newtonsoft.Json from 12.0.3 to 13.0.1", "dependabot/nuget/src/App/Newtonsoft.Json-13.0.1", "NuGet", "Newtonsoft.Json", "12.0.3", "13.0.1")]
    [InlineData("chore(deps): bump express from 4.17.1 to 4.19.2", "dependabot/npm_and_yarn/express-4.19.2", "npm", "express", "4.17.1", "4.19.2")]
    [InlineData("Bump serde from 1.0.100 to v1.0.101", "dependabot/cargo/serde-1.0.101", "Cargo", "serde", "1.0.100", "1.0.101")]
    [InlineData("Bump requests from 2.30.0 to 2.31.0.", "dependabot/pip/requests-2.31.0", "pip", "requests", "2.30.0", "2.31.0")]
    public void ParsesDependabotTitlesAndBranches(string title, string branch, string ecosystem, string package, string from, string to)
    {
        DependabotPullRequest.Parse(title, branch).Should().Be(new BotUpgrade(ecosystem, package, from, to));
    }

    [Theory]
    [InlineData("Bump the nuget group with 3 updates", "dependabot/nuget/src/nuget-abc")]           // grouped: no single upgrade
    [InlineData("Bump actions/checkout from 3 to 4", "dependabot/github_actions/actions/checkout-4")] // not a package ecosystem we label
    [InlineData("Bump x from 1 to 2", "feature/something")]                                          // not a bot branch
    [InlineData("Fix a bug", "dependabot/npm_and_yarn/x-2")]                                         // no bump title
    public void SkipsPullRequestsWithoutASingleLabelableUpgrade(string title, string branch)
    {
        DependabotPullRequest.Parse(title, branch).Should().BeNull();
    }

    private static readonly IReadOnlyList<string> Ignored = DatasetCollector.DefaultIgnoredChecks;

    [Fact]
    public void Label_AnyFailingCheck_IsBreaking()
    {
        var (breaking, conclusion, considered) = CiLabel.FromCheckRuns(
            [("build", "completed", "success"), ("test", "completed", "failure")], Ignored);

        (breaking, conclusion, considered).Should().Be((true, "failure", 2));
    }

    [Fact]
    public void Label_AllPassing_IsNotBreaking()
    {
        var (breaking, _, considered) = CiLabel.FromCheckRuns(
            [("build", "completed", "success"), ("lint", "completed", "skipped")], Ignored);

        breaking.Should().BeFalse();
        considered.Should().Be(2);
    }

    [Theory]
    [InlineData("completed", "cancelled")]
    [InlineData("in_progress", null)]
    public void Label_CancelledOrRunningChecks_GiveNoLabel(string status, string? conclusion)
    {
        CiLabel.FromCheckRuns([("build", status, conclusion)], Ignored).Breaking.Should().BeNull();
    }

    [Fact]
    public void Label_IgnoresBookkeepingChecks_SoTheyCannotDecideTheLabel()
    {
        // A failing CodeQL or license check says nothing about whether the upgrade broke the build
        var (breaking, _, considered) = CiLabel.FromCheckRuns(
            [("build", "completed", "success"), ("CodeQL", "completed", "failure"), ("license/cla", "completed", "failure")], Ignored);

        breaking.Should().BeFalse();
        considered.Should().Be(1);
    }

    [Fact]
    public void Label_NoChecksAtAll_GivesNoLabel()
    {
        CiLabel.FromCheckRuns([], Ignored).Breaking.Should().BeNull();
    }

    // ── collector against a fake GitHub ─────────────────────

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add(path);

            string body;
            if (path.Contains("/pulls?") && path.Contains("page=1"))
            {
                body = """
                    [
                      { "number": 1, "title": "Bump express from 4.17.1 to 5.0.0", "html_url": "https://github.com/o/r/pull/1",
                        "user": { "login": "dependabot[bot]" }, "head": { "ref": "dependabot/npm_and_yarn/express-5.0.0" } },
                      { "number": 2, "title": "Bump lodash from 4.17.20 to 4.17.21", "html_url": "https://github.com/o/r/pull/2",
                        "user": { "login": "dependabot[bot]" }, "head": { "ref": "dependabot/npm_and_yarn/lodash-4.17.21" } },
                      { "number": 3, "title": "Human change", "html_url": "https://github.com/o/r/pull/3",
                        "user": { "login": "alice" }, "head": { "ref": "feature/x" } },
                      { "number": 4, "title": "Bump chalk from 4.0.0 to 5.0.0", "html_url": "https://github.com/o/r/pull/4",
                        "user": { "login": "dependabot[bot]" }, "head": { "ref": "dependabot/npm_and_yarn/chalk-5.0.0" } }
                    ]
                    """;
            }
            else if (path.Contains("/pulls?"))
            {
                body = "[]";
            }
            else if (path.Contains("/pulls/1/commits")) body = """[{ "sha": "sha-1" }]""";
            else if (path.Contains("/pulls/2/commits")) body = """[{ "sha": "sha-2" }]""";
            else if (path.Contains("/pulls/4/commits")) body = """[{ "sha": "sha-4" }]""";
            else if (path.Contains("/commits/sha-1/check-runs"))
                body = """{ "check_runs": [ { "name": "test", "status": "completed", "conclusion": "failure" } ] }""";
            else if (path.Contains("/commits/sha-2/check-runs"))
                body = """{ "check_runs": [ { "name": "test", "status": "completed", "conclusion": "success" } ] }""";
            else if (path.Contains("/commits/sha-4/check-runs"))
                body = """{ "check_runs": [] }""";
            else
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Collector_LabelsFromTheBotsOwnCommit_AndSkipsHumansAndUnlabelablePrs()
    {
        var handler = new FakeGitHub();
        var collector = new DatasetCollector(new HttpClient(handler), token: null);

        var rows = await collector.CollectAsync("o/r", maxRows: 10, maxPullRequestsScanned: 50, Ignored);

        rows.Should().HaveCount(2, "PR 3 is human and PR 4 has no CI signal");
        rows.Single(x => x.Package == "express").Should().Match<DatasetRow>(x => x.Breaking && x.From == "4.17.1" && x.To == "5.0.0" && x.Source.EndsWith("/pull/1"));
        rows.Single(x => x.Package == "lodash").Breaking.Should().BeFalse();
        handler.Requests.Should().Contain(p => p.Contains("/pulls/1/commits"), "the bot's first commit is what gets labeled");
    }

    [Fact]
    public async Task Collector_StopsAtTheRowLimit()
    {
        var collector = new DatasetCollector(new HttpClient(new FakeGitHub()), token: null);

        var rows = await collector.CollectAsync("o/r", maxRows: 1, maxPullRequestsScanned: 50, Ignored);

        rows.Should().HaveCount(1);
    }

    [Fact]
    public async Task Collector_ExplainsRateLimiting()
    {
        var limited = new HttpClient(new StubStatus(HttpStatusCode.Forbidden));
        var collector = new DatasetCollector(limited, token: null);

        var act = () => collector.CollectAsync("o/r", 5, 5, Ignored);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*rate limit*");
    }

    private sealed class StubStatus(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status));
    }

    [Fact]
    public async Task Benchmark_ReportsTrivialBaselinesNextToThePredictor()
    {
        var engine = new RiskEngineService(
            new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance), NullLogger<RiskEngineService>.Instance);
        var rows = new[]
        {
            new LabeledUpgrade { Ecosystem = "npm", Package = "a", From = "1.0.0", To = "2.0.0", Breaking = true },
            new LabeledUpgrade { Ecosystem = "npm", Package = "b", From = "1.0.0", To = "1.0.1", Breaking = false },
            new LabeledUpgrade { Ecosystem = "npm", Package = "c", From = "1.0.0", To = "1.1.0", Breaking = false },
        };

        var result = await BreakingChangeBenchmark.RunAsync(engine, rows);

        result.Baselines["always breaking"].Recall.Should().Be(1);
        result.Baselines["always breaking"].Precision.Should().BeApproximately(1.0 / 3, 1e-9);
        result.Baselines["never breaking"].Accuracy.Should().BeApproximately(2.0 / 3, 1e-9);
        result.Overall.Accuracy.Should().Be(1, "the major-bump heuristic is exact on this tiny sample");
    }
}
