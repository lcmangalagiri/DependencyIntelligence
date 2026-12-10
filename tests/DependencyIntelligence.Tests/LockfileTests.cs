using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.PrAgent;
using DependencyIntelligence.RiskEngine;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class LockfileParserTests
{
    private const string NpmV3 = """
        {
          "name": "app", "lockfileVersion": 3,
          "packages": {
            "": { "name": "app", "dependencies": { "express": "^4.18.0" }, "devDependencies": { "jest": "^29.0.0" } },
            "node_modules/express": { "version": "4.18.2" },
            "node_modules/body-parser": { "version": "1.20.1" },
            "node_modules/express/node_modules/qs": { "version": "6.11.0" },
            "node_modules/@types/node": { "version": "20.1.0" },
            "node_modules/jest": { "version": "29.7.0", "dev": true },
            "node_modules/linked": { "resolved": "../linked", "link": true }
          }
        }
        """;

    [Theory]
    [InlineData("package-lock.json", true)]
    [InlineData("src/web/package-lock.json", true)]
    [InlineData("packages.lock.json", true)]
    [InlineData("Cargo.lock", true)]
    [InlineData("poetry.lock", true)]
    [InlineData("package.json", false)]
    [InlineData("yarn.lock", true)]
    [InlineData("pnpm-lock.yaml", true)]
    [InlineData("Pipfile.lock", true)]
    [InlineData("go.sum", true)]
    [InlineData("composer.lock", false)]
    [InlineData("Gemfile.lock", false)]
    public void IsLockfile_RecognizesSupportedFormats(string path, bool expected)
    {
        LockfileParser.IsLockfile(path).Should().Be(expected);
        if (expected) PrDiffAnalyzer.IsDependencyFile(path).Should().BeTrue();
    }

    [Fact]
    public void Npm_V3_ReadsEveryResolvedPackageAndMarksDirectOnes()
    {
        var packages = LockfileParser.Parse("package-lock.json", NpmV3);

        packages.Should().Contain(p => p.Name == "express" && p.Version == "4.18.2" && p.IsDirect == true);
        packages.Should().Contain(p => p.Name == "jest" && p.IsDirect == true);
        packages.Should().Contain(p => p.Name == "body-parser" && p.IsDirect == false, "top-level but not in the root manifest");
        packages.Should().Contain(p => p.Name == "qs" && p.Version == "6.11.0" && p.IsDirect == false, "nested install paths use the last segment");
        packages.Should().Contain(p => p.Name == "@types/node", "scoped names keep their scope");
        packages.Should().NotContain(p => p.Name == "linked", "workspace links are not packages");
        packages.Should().OnlyContain(p => p.Ecosystem == "npm");
    }

    [Fact]
    public void Npm_V1_ReadsTheNestedTree_WithoutClaimingDirectness()
    {
        const string v1 = """
            { "lockfileVersion": 1, "dependencies": { "a": { "version": "1.0.0", "dependencies": { "b": { "version": "2.0.0" } } } } }
            """;

        var packages = LockfileParser.Parse("package-lock.json", v1);

        packages.Select(p => (p.Name, p.Version)).Should().BeEquivalentTo([("a", "1.0.0"), ("b", "2.0.0")]);
        packages.Should().OnlyContain(p => p.IsDirect == null);
    }

    [Fact]
    public void NuGet_MergesTargetFrameworks_SkipsProjects_AndFlagsDirect()
    {
        const string lockfile = """
            {
              "version": 1,
              "dependencies": {
                "net8.0": {
                  "Newtonsoft.Json": { "type": "Direct", "requested": "[13.0.1, )", "resolved": "13.0.1" },
                  "System.Memory": { "type": "Transitive", "resolved": "4.5.5" },
                  "MyLib": { "type": "Project" }
                },
                "net10.0": {
                  "Newtonsoft.Json": { "type": "Direct", "resolved": "13.0.1" }
                }
              }
            }
            """;

        var packages = LockfileParser.Parse("packages.lock.json", lockfile);

        packages.Should().HaveCount(2);
        packages.Should().Contain(p => p.Name == "Newtonsoft.Json" && p.IsDirect == true && p.Ecosystem == "NuGet");
        packages.Should().Contain(p => p.Name == "System.Memory" && p.IsDirect == false);
    }

    [Fact]
    public void Cargo_ReadsRegistryPackages_AndSkipsTheWorkspaceItself()
    {
        const string lockfile = """
            version = 3

            [[package]]
            name = "myapp"
            version = "0.1.0"
            dependencies = [
             "serde",
            ]

            [[package]]
            name = "serde"
            version = "1.0.195"
            source = "registry+https://github.com/rust-lang/crates.io-index"
            checksum = "abc"

            [[package]]
            name = "serde_derive"
            version = "1.0.195"
            source = "registry+https://github.com/rust-lang/crates.io-index"
            dependencies = [
             "proc-macro2",
            ]
            """;

        var packages = LockfileParser.Parse("Cargo.lock", lockfile);

        packages.Select(p => p.Name).Should().Equal("serde", "serde_derive");
        packages.Should().OnlyContain(p => p.Ecosystem == "Cargo" && p.IsDirect == null);
    }

    [Fact]
    public void Poetry_ReadsPackagesIncludingThoseWithSubTables()
    {
        const string lockfile = """
            [[package]]
            name = "requests"
            version = "2.31.0"
            description = "Python HTTP for Humans."

            [package.dependencies]
            urllib3 = ">=1.21.1,<3"

            [[package]]
            name = "urllib3"
            version = "2.0.7"

            [metadata]
            lock-version = "2.0"
            """;

        var packages = LockfileParser.Parse("poetry.lock", lockfile);

        packages.Select(p => (p.Name, p.Version)).Should().BeEquivalentTo([("requests", "2.31.0"), ("urllib3", "2.0.7")]);
        packages.Should().OnlyContain(p => p.Ecosystem == "pip");
    }

    [Fact]
    public void MalformedJson_ThrowsFormatExceptionNamingTheFile()
    {
        var act = () => LockfileParser.Parse("web/package-lock.json", "{ not json");

        act.Should().Throw<FormatException>().WithMessage("*web/package-lock.json*");
    }

    [Fact]
    public void NpmLockfileThatIsNotAnObject_IsRejected()
    {
        var act = () => LockfileParser.Parse("package-lock.json", "[1, 2]");

        act.Should().Throw<FormatException>();
    }
}

public class LockfileComparerTests
{
    private static string NpmLock(params (string Path, string Version)[] packages)
    {
        var entries = string.Join(",", packages.Select(p => $"\"{p.Path}\": {{ \"version\": \"{p.Version}\" }}"));
        return $$"""{ "lockfileVersion": 3, "packages": { "": { "dependencies": { "express": "^4" } }, {{entries}} } }""";
    }

    [Fact]
    public void FindsUpgradedAddedAndRemovedPackages_AndFlagsTransitiveOnes()
    {
        var before = NpmLock(("node_modules/express", "4.18.2"), ("node_modules/old-helper", "1.0.0"));
        var after = NpmLock(("node_modules/express", "4.19.2"), ("node_modules/cookie", "0.6.0"));

        var changes = LockfileComparer.Compare("package-lock.json", before, after);

        changes.Should().HaveCount(3);
        var express = changes.Single(c => c.PackageName == "express");
        express.ChangeType.Should().Be(ChangeType.Upgraded);
        (express.OldVersion, express.NewVersion).Should().Be(("4.18.2", "4.19.2"));
        express.IsTransitive.Should().BeFalse("express is in the root manifest");

        var cookie = changes.Single(c => c.PackageName == "cookie");
        cookie.ChangeType.Should().Be(ChangeType.Added);
        cookie.IsTransitive.Should().BeTrue();

        changes.Single(c => c.PackageName == "old-helper").ChangeType.Should().Be(ChangeType.Removed);
    }

    [Fact]
    public void Downgrade_IsReportedAsDowngrade()
    {
        var changes = LockfileComparer.Compare("package-lock.json",
            NpmLock(("node_modules/a", "2.0.0")), NpmLock(("node_modules/a", "1.9.0")));

        changes.Should().ContainSingle().Which.ChangeType.Should().Be(ChangeType.Downgraded);
    }

    [Fact]
    public void UnchangedLockfile_HasNoChanges()
    {
        var lockfile = NpmLock(("node_modules/a", "1.0.0"));

        LockfileComparer.Compare("package-lock.json", lockfile, lockfile).Should().BeEmpty();
    }

    [Fact]
    public void NewLockfile_IsAllAdded_AndDeletedLockfile_IsAllRemoved()
    {
        var lockfile = NpmLock(("node_modules/a", "1.0.0"), ("node_modules/b", "2.0.0"));

        LockfileComparer.Compare("package-lock.json", null, lockfile).Should().OnlyContain(c => c.ChangeType == ChangeType.Added).And.HaveCount(2);
        LockfileComparer.Compare("package-lock.json", lockfile, null).Should().OnlyContain(c => c.ChangeType == ChangeType.Removed).And.HaveCount(2);
        LockfileComparer.Compare("package-lock.json", null, null).Should().BeEmpty();
    }

    [Fact]
    public void SeveralVersionsOfOnePackage_ArePairedThenLeftoversReported()
    {
        var before = NpmLock(("node_modules/qs", "6.10.0"), ("node_modules/x/node_modules/qs", "6.11.0"));
        var after = NpmLock(("node_modules/qs", "6.11.2"));

        var changes = LockfileComparer.Compare("package-lock.json", before, after);

        changes.Should().HaveCount(2);
        changes.Should().Contain(c => c.ChangeType == ChangeType.Upgraded && c.OldVersion == "6.10.0" && c.NewVersion == "6.11.2");
        changes.Should().Contain(c => c.ChangeType == ChangeType.Removed && c.OldVersion == "6.11.0");
    }
}

public sealed class LockfileAnalysisTests : IDisposable
{
    private readonly string _repoDir = Path.Combine(Path.GetTempPath(), "depintel-lock-" + Guid.NewGuid().ToString("N"));
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);
    private readonly PrAnalysisOrchestrator _orchestrator;
    private readonly RepositoryScanner _scanner;

    public LockfileAnalysisTests()
    {
        var risk = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);
        _orchestrator = new PrAnalysisOrchestrator(new PrDiffAnalyzer(), risk, _graph,
            NullLogger<PrAnalysisOrchestrator>.Instance);
        _scanner = new RepositoryScanner(new PrDiffAnalyzer(), _graph, NullLogger<RepositoryScanner>.Instance);
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose() => Directory.Delete(_repoDir, recursive: true);

    private static string NpmLock(params (string Path, string Version)[] packages)
    {
        var entries = string.Join(",", packages.Select(p => $"\"{p.Path}\": {{ \"version\": \"{p.Version}\" }}"));
        return $$"""{ "lockfileVersion": 3, "packages": { "": { "dependencies": { "express": "^4" } }, {{entries}} } }""";
    }

    private static PrFileDiff LockDiff(string? before, string? after)
        => new() { Path = "package-lock.json", DiffContent = "", BaseContent = before, HeadContent = after };

    [Fact]
    public async Task LockfileVersionWins_OverTheManifestRangeForTheSamePackage()
    {
        var manifest = new PrFileDiff
        {
            Path = "package.json",
            DiffContent = string.Join('\n',
                "   \"dependencies\": {",
                "-    \"express\": \"^4.18.0\"",
                "+    \"express\": \"^4.19.0\"",
                "   }")
        };
        var lockfile = LockDiff(
            NpmLock(("node_modules/express", "4.18.2")),
            NpmLock(("node_modules/express", "4.19.2"), ("node_modules/cookie", "0.6.0")));

        var report = await _orchestrator.AnalyzeAsync([manifest, lockfile]);

        report.Changes.Should().HaveCount(2, "the manifest edit and the lockfile entry describe the same express upgrade");
        var express = report.Changes.Single(c => c.Change.PackageName == "express").Change;
        (express.OldVersion, express.NewVersion).Should().Be(("4.18.2", "4.19.2"));
    }

    [Fact]
    public async Task NewTransitiveDependency_IsNotTreatedAsADecisionForAHuman()
    {
        var lockfile = LockDiff(
            NpmLock(("node_modules/express", "4.18.2")),
            NpmLock(("node_modules/express", "4.18.3"), ("node_modules/cookie", "0.6.0")));

        var report = await _orchestrator.AnalyzeAsync([lockfile]);

        report.MergeSignal.Should().Be(MergeSignal.LowRisk, string.Join("; ", report.MergeReasons));
        report.Changes.Single(c => c.Change.PackageName == "cookie").Risk!.RiskFactors
            .Should().Contain(f => f.Contains("New transitive dependency"));
    }

    [Fact]
    public async Task NewDirectDependencyInLockfile_StillNeedsReview()
    {
        var before = NpmLock(("node_modules/express", "4.18.2"));
        var after = """
            { "lockfileVersion": 3, "packages": {
              "": { "dependencies": { "express": "^4", "left-pad": "^1" } },
              "node_modules/express": { "version": "4.18.2" },
              "node_modules/left-pad": { "version": "1.3.0" } } }
            """;

        var report = await _orchestrator.AnalyzeAsync([LockDiff(before, after)]);

        report.MergeSignal.Should().Be(MergeSignal.NeedsReview);
        report.MergeReasons.Should().Contain(r => r.Contains("left-pad") && r.Contains("new dependency"));
    }

    [Fact]
    public async Task MalformedLockfile_IsReportedAsAWarningInsteadOfFailingTheRun()
    {
        var report = await _orchestrator.AnalyzeAsync([LockDiff("{ nope", "{ nope")]);

        report.Warnings.Should().ContainSingle().Which.Should().Contain("package-lock.json").And.Contain("could not be analyzed");
    }

    [Fact]
    public async Task LockfileWithoutGitContents_IsReportedAsAWarning()
    {
        var report = await _orchestrator.AnalyzeAsync([LockDiff(null, null)]);

        report.Warnings.Should().ContainSingle().Which.Should().Contain("git checkout");
    }

    [Fact]
    public async Task BigLockfileUpdate_IsAnalyzedInFullAndKeepsOrder()
    {
        var before = NpmLock(Enumerable.Range(0, 120).Select(i => ($"node_modules/pkg-{i:000}", "1.0.0")).ToArray());
        var after = NpmLock(Enumerable.Range(0, 120).Select(i => ($"node_modules/pkg-{i:000}", "1.0.1")).ToArray());

        var report = await _orchestrator.AnalyzeAsync([LockDiff(before, after)]);

        report.Changes.Should().HaveCount(120);
        report.Changes.Select(c => c.Change.PackageName).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task Scanner_AddsEveryLockedPackageToTheGraph_IncludingTransitiveOnes()
    {
        File.WriteAllText(Path.Combine(_repoDir, "package-lock.json"),
            NpmLock(("node_modules/express", "4.18.2"), ("node_modules/express/node_modules/qs", "6.11.0")));

        var result = await _scanner.ScanAsync(new DirectoryFileSource(_repoDir), "repo-1", "My.Repo");

        result.Packages.Should().Be(2);
        (await _graph.GetNodeAsync(NodeIds.For("npm", "qs", "6.11.0"))).Should().NotBeNull();
        (await _graph.GetAffectedRepositoriesAsync(NodeIds.For("npm", "qs", "6.11.0"))).Should().ContainSingle(r => r.Id == "repo-1");
    }

    [Fact]
    public void LargeReports_ListTheRiskiestRowsAndCountTheRest()
    {
        var changes = Enumerable.Range(0, 100).Select(i => new AnalyzedChange
        {
            Change = new DependencyChange { PackageName = $"pkg-{i:000}", Ecosystem = "npm", ChangeType = ChangeType.Upgraded, OldVersion = "1.0.0", NewVersion = "1.0.1" },
            Risk = new RiskScore { Id = $"r{i}", TargetNodeId = $"pkg-{i:000}", Level = i == 99 ? RiskLevel.High : RiskLevel.Low }
        }).ToList();

        var markdown = PrCommentReporter.RenderMarkdown(new PrAnalysisReport { Changes = changes }, maxTableRows: 40);

        markdown.Should().Contain("60 more change(s) not shown");
        markdown.IndexOf("pkg-099", StringComparison.Ordinal).Should().BeLessThan(markdown.IndexOf("pkg-000", StringComparison.Ordinal), "the High-risk row comes first");
        markdown.Should().NotContain("pkg-050");
        PrCommentReporter.RenderMarkdown(new PrAnalysisReport { Changes = changes }, maxTableRows: 1000).Should().Contain("pkg-050");
    }

    [Fact]
    public void HugeReports_AreCutBelowTheCommentLimit_ButKeepTheFooter()
    {
        var report = new PrAnalysisReport { Warnings = Enumerable.Range(0, 3000).Select(i => $"warning number {i:0000} with some padding text").ToList() };

        var markdown = PrCommentReporter.RenderMarkdown(report);

        markdown.Length.Should().BeLessThan(65_536);
        markdown.Should().Contain("truncated").And.Contain(DependencyIntelligence.Core.Disclaimer.Short);
    }
}
