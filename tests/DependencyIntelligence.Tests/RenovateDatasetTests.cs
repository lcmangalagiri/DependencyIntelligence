using System.Net;
using System.Text;
using DependencyIntelligence.DatasetBuilder;
using FluentAssertions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class RenovateDatasetTests
{
    private const string Body = """
        This PR contains the following updates:

        | Package | Change | Age | Adoption | Passing | Confidence |
        |---|---|---|---|---|---|
        | [lodash](https://lodash.com/) ([source](https://github.com/lodash/lodash)) | [`4.17.20` -> `4.17.21`](https://renovatebot.com/diffs/npm/lodash/4.17.20/4.17.21) | ![age](x) | ![adoption](y) | ![passing](z) | ![confidence](w) |
        """;

    [Theory]
    [InlineData("Update dependency lodash to v4.17.21", "lodash", "4.17.21")]
    [InlineData("chore(deps): update dependency @types/node to v20.1.4", "@types/node", "20.1.4")]
    [InlineData("fix(deps): update dependency Newtonsoft.Json to 13.0.1", "Newtonsoft.Json", "13.0.1")]
    [InlineData("Update serde to v1.0.195", "serde", "1.0.195")]
    public void ParsesRenovateTitles(string title, string name, string to)
    {
        RenovatePullRequest.ParseTitle(title).Should().Be((name, to));
    }

    [Theory]
    [InlineData("Update all non-major dependencies")]
    [InlineData("Update dependency lodash to v4.17.21 (#123)")]
    [InlineData("Configure Renovate")]
    [InlineData("Bump lodash from 4.17.20 to 4.17.21")]
    public void SkipsTitlesThatNameNoSingleUpgrade(string title)
    {
        RenovatePullRequest.ParseTitle(title).Should().BeNull();
    }

    [Fact]
    public void TakesThePreviousVersionFromTheBodyAndTheEcosystemFromTheFiles()
    {
        var upgrade = RenovatePullRequest.Parse("Update dependency lodash to v4.17.21", Body, ["package.json", "package-lock.json"]);

        upgrade.Should().Be(new BotUpgrade("npm", "lodash", "4.17.20", "4.17.21"));
    }

    [Fact]
    public void CleansRangePrefixesInTheChangeCell()
    {
        const string body = "| [x](u) | [`^1.2.0` -> `^1.3.0`](https://renovatebot.com/diffs) |";

        RenovatePullRequest.Parse("Update dependency x to v1.3.0", body, ["package.json"])!
            .Should().Be(new BotUpgrade("npm", "x", "1.2.0", "1.3.0"));
    }

    [Theory]
    [InlineData(new[] { "src/App/App.csproj" }, "NuGet")]
    [InlineData(new[] { "Directory.Packages.props" }, "NuGet")]
    [InlineData(new[] { "backend/requirements.txt" }, "pip")]
    [InlineData(new[] { "Cargo.toml", "Cargo.lock" }, "Cargo")]
    [InlineData(new[] { "pom.xml" }, "Maven")]
    [InlineData(new[] { "go.mod", "go.sum" }, "Go")]
    public void RecognizesTheEcosystemFromChangedFiles(string[] files, string expected)
    {
        RenovatePullRequest.EcosystemOf(files).Should().Be(expected);
    }

    [Fact]
    public void AmbiguousOrUnrecognizedFiles_GiveNoEcosystem()
    {
        RenovatePullRequest.EcosystemOf(["package.json", "Cargo.toml"]).Should().BeNull("two ecosystems in one PR is ambiguous");
        RenovatePullRequest.EcosystemOf(["README.md", ".github/workflows/ci.yml"]).Should().BeNull();
        RenovatePullRequest.EcosystemOf([]).Should().BeNull();
    }

    [Fact]
    public void BodiesWithoutAChangeCell_AreSkipped()
    {
        RenovatePullRequest.Parse("Update dependency lodash to v4.17.21", "No table here", ["package.json"]).Should().BeNull();
        RenovatePullRequest.Parse("Update dependency lodash to v4.17.21", null, ["package.json"]).Should().BeNull();
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            string body;

            if (path.Contains("/pulls?") && path.Contains("page=1"))
            {
                var renovateBody = Body.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
                body = $$"""
                    [
                      { "number": 7, "title": "Update dependency lodash to v4.17.21", "html_url": "https://github.com/o/r/pull/7",
                        "user": { "login": "renovate[bot]" }, "head": { "ref": "renovate/lodash-4.x" }, "body": "{{renovateBody}}" },
                      { "number": 8, "title": "Update all non-major dependencies", "html_url": "https://github.com/o/r/pull/8",
                        "user": { "login": "renovate[bot]" }, "head": { "ref": "renovate/all-minor-patch" }, "body": "{{renovateBody}}" },
                      { "number": 9, "title": "Bump chalk from 4.0.0 to 5.0.0", "html_url": "https://github.com/o/r/pull/9",
                        "user": { "login": "dependabot[bot]" }, "head": { "ref": "dependabot/npm_and_yarn/chalk-5.0.0" } }
                    ]
                    """;
            }
            else if (path.Contains("/pulls?")) body = "[]";
            else if (path.Contains("/pulls/7/files")) body = """[{ "filename": "package.json" }, { "filename": "package-lock.json" }]""";
            else if (path.Contains("/pulls/7/commits")) body = """[{ "sha": "sha-7" }]""";
            else if (path.Contains("/pulls/9/commits")) body = """[{ "sha": "sha-9" }]""";
            else if (path.Contains("/commits/sha-7/check-runs")) body = """{ "check_runs": [ { "name": "test", "status": "completed", "conclusion": "success" } ] }""";
            else if (path.Contains("/commits/sha-9/check-runs")) body = """{ "check_runs": [ { "name": "test", "status": "completed", "conclusion": "failure" } ] }""";
            else return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Collector_MinesBothBots_AndRecordsWhichOneOpenedEachPullRequest()
    {
        var collector = new DatasetCollector(new HttpClient(new FakeGitHub()), token: null);

        var rows = await collector.CollectAsync("o/r", 10, 50, DatasetCollector.DefaultIgnoredChecks);

        rows.Should().HaveCount(2, "the grouped Renovate update has no single upgrade");
        rows.Single(r => r.Package == "lodash").Should().Match<DatasetRow>(
            r => r.Bot == "renovate" && r.From == "4.17.20" && r.To == "4.17.21" && !r.Breaking && r.Ecosystem == "npm");
        rows.Single(r => r.Package == "chalk").Should().Match<DatasetRow>(r => r.Bot == "dependabot" && r.Breaking);
    }
}
