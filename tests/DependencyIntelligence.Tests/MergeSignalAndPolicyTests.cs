using System.Net;
using System.Text;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.PrAgent;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class MergeSignalTests
{
    private static AnalyzedChange Change(
        ChangeType type = ChangeType.Upgraded,
        double breaking = 0.1,
        string[]? advisories = null,
        string[]? factors = null,
        string name = "pkg") => new()
    {
        Change = new DependencyChange { PackageName = name, Ecosystem = "NuGet", ChangeType = type, OldVersion = "1.0.0", NewVersion = "1.0.1" },
        Risk = new RiskScore
        {
            Id = "r", TargetNodeId = name, BreakingChangeRisk = breaking, MajorVersionBump = breaking > 0.5,
            AdvisoryIds = advisories?.ToList() ?? [], RiskFactors = factors?.ToList() ?? []
        }
    };

    private static (MergeSignal Signal, List<string> Reasons) Decide(
        IReadOnlyList<AnalyzedChange> changes, RiskLevel max = RiskLevel.Low, bool block = false, PrPolicy? policy = null)
        => PrAnalysisOrchestrator.DetermineMergeSignal(changes, max, block, policy ?? new PrPolicy());

    [Fact]
    public void NoChanges_IsNone() => Decide([]).Signal.Should().Be(MergeSignal.None);

    [Fact]
    public void QuietPatchUpgrade_IsLowRisk()
    {
        var (signal, reasons) = Decide([Change()]);

        signal.Should().Be(MergeSignal.LowRisk);
        reasons.Should().BeEmpty();
    }

    [Fact]
    public void RemovalOnly_WithNoRiskScore_IsLowRisk()
    {
        var removal = new AnalyzedChange
        {
            Change = new DependencyChange { PackageName = "old", Ecosystem = "NuGet", ChangeType = ChangeType.Removed, OldVersion = "1.0.0" }
        };

        Decide([removal]).Signal.Should().Be(MergeSignal.LowRisk);
    }

    [Fact]
    public void Critical_IsBlocked() => Decide([Change()], RiskLevel.Critical, block: true).Signal.Should().Be(MergeSignal.Blocked);

    [Theory]
    [InlineData(ChangeType.Added, "new dependency")]
    [InlineData(ChangeType.Downgraded, "downgrade")]
    public void NewOrDowngradedPackages_NeedReview(ChangeType type, string expectedReason)
    {
        var (signal, reasons) = Decide([Change(type)]);

        signal.Should().Be(MergeSignal.NeedsReview);
        reasons.Should().Contain(r => r.Contains(expectedReason));
    }

    [Fact]
    public void MajorBump_NeedsReview() =>
        Decide([Change(breaking: 0.9)]).Reasons.Should().Contain(r => r.Contains("major version bump"));

    [Fact]
    public void KnownAdvisory_NeedsReview_EvenIfOverallRiskIsLow()
    {
        var (signal, reasons) = Decide([Change(advisories: ["GHSA-1"])]);

        signal.Should().Be(MergeSignal.NeedsReview);
        reasons.Should().Contain(r => r.Contains("GHSA-1"));
    }

    [Fact]
    public void UnassessedSecurityData_NeedsReview()
    {
        var (signal, reasons) = Decide([Change(factors: ["No vulnerability data source for ecosystem 'vcpkg' (x); security risk not assessed"])]);

        signal.Should().Be(MergeSignal.NeedsReview);
        reasons.Should().Contain(r => r.Contains("security data unavailable"));
    }

    [Fact]
    public void OverallRiskAbovePolicyLimit_NeedsReview_AndPolicyCanRaiseTheLimit()
    {
        Decide([Change()], RiskLevel.Medium).Signal.Should().Be(MergeSignal.NeedsReview);
        Decide([Change()], RiskLevel.Medium, policy: new PrPolicy { AutoMergeMaxRisk = RiskLevel.Medium }).Signal
            .Should().Be(MergeSignal.LowRisk);
    }

    [Fact]
    public void OutputValues_AreStableKebabCase()
    {
        MergeSignal.LowRisk.ToOutputValue().Should().Be("low-risk");
        MergeSignal.NeedsReview.ToOutputValue().Should().Be("needs-review");
        MergeSignal.Blocked.ToOutputValue().Should().Be("blocked");
        MergeSignal.None.ToOutputValue().Should().Be("none");
    }

    // ── markdown ────────────────────────────────────────────

    [Fact]
    public void Markdown_ShowsSignal_PackageLink_AndSecurityFix()
    {
        var change = Change(type: ChangeType.Upgraded, advisories: ["GHSA-1"], name: "Newtonsoft.Json");
        var withFix = new AnalyzedChange
        {
            Change = change.Change,
            Risk = new RiskScore
            {
                Id = "r", TargetNodeId = "n", AdvisoryIds = ["GHSA-1"], SuggestedMinimumVersion = "13.0.1"
            }
        };
        var report = new PrAnalysisReport
        {
            Changes = [withFix], MergeSignal = MergeSignal.NeedsReview, MergeReasons = ["Newtonsoft.Json: known advisories (GHSA-1)"]
        };

        var markdown = PrCommentReporter.RenderMarkdown(report);

        markdown.Should().Contain("Merge signal:").And.Contain("needs review");
        markdown.Should().Contain("https://www.nuget.org/packages/Newtonsoft.Json/1.0.1");
        markdown.Should().Contain("Security fixes").And.Contain("Upgrade to 13.0.1 or later");
    }

    // ── package links ───────────────────────────────────────

    [Theory]
    [InlineData("NuGet", "Serilog", "3.1.1", "https://www.nuget.org/packages/Serilog/3.1.1")]
    [InlineData("npm", "react", "^18.2.0", "https://www.npmjs.com/package/react/v/18.2.0")]
    [InlineData("npm", "@types/node", "20.0.0", "https://www.npmjs.com/package/@types/node")]
    [InlineData("pip", "requests", "2.31.0", "https://pypi.org/project/requests/2.31.0/")]
    [InlineData("Cargo", "serde", "1.0.195", "https://crates.io/crates/serde/1.0.195")]
    public void PackageLinks_PointToTheRegistryPage(string ecosystem, string name, string version, string expected)
        => PackageLinks.For(ecosystem, name, version).Should().Be(expected);

    [Theory]
    [InlineData("NuGet", "Microsoft.Extensions.Logging.Abstractions", "11.*", "https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions")]
    [InlineData("npm", "react", "18.x", "https://www.npmjs.com/package/react")]
    [InlineData("npm", "left-pad", ">=1.0.0 <2.0.0", "https://www.npmjs.com/package/left-pad")]
    [InlineData("NuGet", "Pinned", "[1.0, 2.0)", "https://www.nuget.org/packages/Pinned")]
    [InlineData("Go", "github.com/x/y", "v1.*", "https://pkg.go.dev/github.com/x/y")]
    public void PackageLinks_PointToThePackagePageWhenTheVersionIsARangeOrWildcard(string ecosystem, string name, string version, string expected)
        => PackageLinks.For(ecosystem, name, version).Should().Be(expected);

    [Theory]
    [InlineData("vcpkg")]
    [InlineData("Maven")]
    [InlineData("Conan")]
    public void PackageLinks_AreNullWhereNoPredictablePageExists(string ecosystem)
        => PackageLinks.For(ecosystem, "x", "1.0").Should().BeNull();
}

public sealed class PolicyFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "depintel-policy-" + Guid.NewGuid().ToString("N"));

    public PolicyFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string json)
    {
        var path = Path.Combine(_dir, ".dependency-intelligence.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void MissingFile_GivesDefaults()
    {
        var policy = PolicyFile.Load(Path.Combine(_dir, "nope.json"));

        policy.RiskEngine.SecurityWeight.Should().Be(0.2);
        policy.ToPolicy().AutoMergeMaxRisk.Should().Be(RiskLevel.Low);
        policy.ToPolicy().ApplyLabels.Should().BeTrue();
        policy.ToPolicy().PostComment.Should().BeTrue();
    }

    [Fact]
    public void File_OverridesWeightsLimitAndLabels_AllowingCommentsAndCaseInsensitiveNames()
    {
        var path = Write("""
            {
              // weight security more heavily
              "riskEngine": { "securityWeight": 0.5 },
              "AutoMerge": { "maxRisk": "Medium" },
              "labels": { "apply": false },
            }
            """);

        var policy = PolicyFile.Load(path);

        policy.RiskEngine.SecurityWeight.Should().Be(0.5);
        policy.RiskEngine.BreakingChangeWeight.Should().Be(0.3, "unspecified weights keep their defaults");
        policy.ToPolicy().AutoMergeMaxRisk.Should().Be(RiskLevel.Medium);
        policy.ToPolicy().ApplyLabels.Should().BeFalse();
    }

    [Fact]
    public void MalformedFile_FailsWithTheFileNameInTheMessage()
    {
        var path = Write("{ not json");

        var act = () => PolicyFile.Load(path);

        act.Should().Throw<FormatException>().WithMessage($"*{Path.GetFileName(path)}*");
    }

    [Fact]
    public void UnknownRiskLevel_IsRejected()
    {
        var path = Write("""{ "autoMerge": { "maxRisk": "Extreme" } }""");

        var act = () => PolicyFile.Load(path);

        act.Should().Throw<FormatException>();
    }
}

public class GitHubLabelTests
{
    private sealed record Recorded(HttpMethod Method, string Path, string? Body);

    private sealed class FakeGitHub(string existingLabelsJson, HttpStatusCode postStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<Recorded> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Recorded(request.Method, request.RequestUri!.AbsolutePath, body));

            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(existingLabelsJson, Encoding.UTF8, "application/json") };
            if (request.Method == HttpMethod.Delete)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            return new HttpResponseMessage(postStatus) { Content = new StringContent("[]") };
        }
    }

    private static GitHubPrReporter Reporter(FakeGitHub handler)
    {
        var reporter = new GitHubPrReporter(new HttpClient(handler), NullLogger<GitHubPrReporter>.Instance);
        reporter.Configure("https://api.github.test", "me/demo", 7, "token");
        return reporter;
    }

    private static PrAnalysisReport ReportAt(RiskLevel level) => new()
    {
        OverallRisk = level,
        Changes = [new AnalyzedChange { Change = new DependencyChange { PackageName = "p", Ecosystem = "NuGet", ChangeType = ChangeType.Upgraded } }]
    };

    [Fact]
    public async Task Apply_ReplacesOnlyOurOldLabel_AndAddsTheNewOne()
    {
        var handler = new FakeGitHub("""[{"name":"dependency-risk: low"},{"name":"bug"},{"name":"dependency-risk: high"}]""");

        var ok = await Reporter(handler).ApplyRiskLabelAsync(ReportAt(RiskLevel.High));

        ok.Should().BeTrue();
        var deletes = handler.Requests.Where(r => r.Method == HttpMethod.Delete).ToList();
        deletes.Should().ContainSingle("only the stale 'low' label is ours and different").Which.Path
            .Should().EndWith("/labels/dependency-risk%3A%20low");
        var post = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        post.Path.Should().Be("/repos/me/demo/issues/7/labels");
        post.Body.Should().Contain("dependency-risk: high");
    }

    [Fact]
    public async Task Apply_WhenTokenLacksPermission_ReturnsFalseWithoutThrowing()
    {
        var handler = new FakeGitHub("[]", HttpStatusCode.Forbidden);

        (await Reporter(handler).ApplyRiskLabelAsync(ReportAt(RiskLevel.Low))).Should().BeFalse();
    }

    [Fact]
    public async Task Apply_WithNoDependencyChanges_DoesNothing()
    {
        var handler = new FakeGitHub("[]");

        (await Reporter(handler).ApplyRiskLabelAsync(new PrAnalysisReport())).Should().BeTrue();
        handler.Requests.Should().BeEmpty();
    }
}
