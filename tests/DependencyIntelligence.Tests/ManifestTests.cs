using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.PrAgent;
using DependencyIntelligence.RiskEngine;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class ManifestParserTests
{
    private static IEnumerable<(string Name, string Version)> Pairs(IReadOnlyList<LockedPackage> packages)
        => packages.Select(p => (p.Name, p.Version));

    [Theory]
    [InlineData("package.json")]
    [InlineData("src/App/App.csproj")]
    [InlineData("a/b/Lib.vbproj")]
    [InlineData("Directory.Packages.props")]
    [InlineData("packages.config")]
    [InlineData("services/api/pom.xml")]
    [InlineData("requirements.txt")]
    [InlineData("go.mod")]
    public void CanParse_RecognizesSupportedManifests(string path)
    {
        ManifestParser.CanParse(path).Should().BeTrue();
        PrDiffAnalyzer.IsDependencyFile(path).Should().BeTrue();
    }

    [Fact]
    public void PackageJson_ReadsDependencySections_AndSkipsSpecifiersThatAreNotVersions()
    {
        const string json = """
            {
              // comments and trailing commas are tolerated
              "name": "app",
              "dependencies": { "express": "^4.18.0", "local": "file:../local", "ws": "workspace:*", "tag": "latest", "alias": "npm:other@1", },
              "devDependencies": { "jest": "~29.7.0" },
              "optionalDependencies": { "fsevents": "2.3.3" },
              "peerDependencies": { "react": "^18" }
            }
            """;

        var packages = ManifestParser.Parse("package.json", json);

        Pairs(packages).Should().BeEquivalentTo([("express", "^4.18.0"), ("jest", "~29.7.0"), ("fsevents", "2.3.3")]);
        packages.Should().OnlyContain(p => p.Ecosystem == "npm" && p.IsDirect == true);
    }

    [Fact]
    public void PackageJson_OnASingleLine_IsReadCorrectly()
    {
        var before = ManifestParser.Parse("package.json", """{"dependencies":{"express":"^4.18.0"}}""");
        var after = ManifestParser.Parse("package.json", """{"dependencies":{"express":"^4.19.0"}}""");

        var changes = PackageSetComparer.Compare(before, after);

        changes.Should().ContainSingle().Which.Should().Match<DependencyChange>(
            c => c.ChangeType == ChangeType.Upgraded && c.OldVersion == "^4.18.0" && c.NewVersion == "^4.19.0" && c.IsTransitive == false);
    }

    [Fact]
    public void MalformedJson_ThrowsFormatExceptionNamingTheFile()
    {
        var act = () => ManifestParser.Parse("web/package.json", "{ nope");

        act.Should().Throw<FormatException>().WithMessage("*web/package.json*");
    }

    [Fact]
    public void MsBuild_ReadsVersionAttributesChildElementsUpdatesAndBrackets_AndSkipsUnresolvableOnes()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.1" />
                <PackageReference Include="Serilog">
                  <Version>3.0.0</Version>
                </PackageReference>
                <PackageReference Update="Moq" Version="[4.20.0]" />
                <PackageReference Include="Pinned" Version="[1.0.0, 2.0.0)" />
                <PackageReference Include="FromProperty" Version="$(FooVersion)" />
                <PackageReference Include="Central" />
                <PackageReference Include="Floating" Version="1.*" />
              </ItemGroup>
            </Project>
            """;

        Pairs(ManifestParser.Parse("src/App.csproj", csproj)).Should().BeEquivalentTo(
            [("Newtonsoft.Json", "13.0.1"), ("Serilog", "3.0.0"), ("Moq", "4.20.0"), ("Pinned", "1.0.0"), ("Floating", "1.*")]);
    }

    [Fact]
    public async Task DependabotBumpOfAFloatingVersion_IsDetected_NotReportedAsZeroChanges()
    {
        // The exact change Dependabot made in this repository: Version="10.*" became Version="11.*"
        var graph = new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance);
        var orchestrator = new PrAnalysisOrchestrator(new PrDiffAnalyzer(), new RiskEngineService(graph, NullLogger<RiskEngineService>.Instance), graph,
            NullLogger<PrAnalysisOrchestrator>.Instance);
        const string before = """<Project><ItemGroup><PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="10.*" /></ItemGroup></Project>""";
        const string after = """<Project><ItemGroup><PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="11.*" /></ItemGroup></Project>""";

        var report = await orchestrator.AnalyzeAsync([new PrFileDiff { Path = "src/Lib/Lib.csproj", DiffContent = "", BaseContent = before, HeadContent = after }]);

        var change = report.Changes.Should().ContainSingle().Subject;
        (change.Change.OldVersion, change.Change.NewVersion).Should().Be(("10.*", "11.*"));
        change.Risk!.MajorVersionBump.Should().BeTrue();
        report.MergeSignal.Should().Be(MergeSignal.NeedsReview, "a major bump needs a person");
    }

    [Fact]
    public async Task ADependencyFileThatChangedWithoutAnyPackageChange_SaysSoInsteadOfReportingACleanZero()
    {
        var graph = new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance);
        var orchestrator = new PrAnalysisOrchestrator(new PrDiffAnalyzer(), new RiskEngineService(graph, NullLogger<RiskEngineService>.Instance), graph,
            NullLogger<PrAnalysisOrchestrator>.Instance);
        const string before = """<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";
        const string after = """<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""";

        var report = await orchestrator.AnalyzeAsync([new PrFileDiff { Path = "App.csproj", DiffContent = "", BaseContent = before, HeadContent = after }]);

        report.Changes.Should().BeEmpty();
        report.Warnings.Should().ContainSingle().Which.Should().Contain("App.csproj").And.Contain("no package was added, removed or moved");
    }

    [Fact]
    public async Task NoDependencyFilesAtAll_ProducesNoWarning()
    {
        var graph = new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance);
        var orchestrator = new PrAnalysisOrchestrator(new PrDiffAnalyzer(), new RiskEngineService(graph, NullLogger<RiskEngineService>.Instance), graph,
            NullLogger<PrAnalysisOrchestrator>.Instance);

        var report = await orchestrator.AnalyzeAsync([new PrFileDiff { Path = "README.md", DiffContent = "+hello" }]);

        report.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void MsBuild_HandlesTheOldStyleXmlNamespace()
    {
        const string csproj = """
            <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemGroup><PackageReference Include="Newtonsoft.Json"><Version>12.0.3</Version></PackageReference></ItemGroup>
            </Project>
            """;

        Pairs(ManifestParser.Parse("App.csproj", csproj)).Should().Equal(("Newtonsoft.Json", "12.0.3"));
    }

    [Fact]
    public void MovingTheVersionToAChildElement_IsNotMistakenForARemovalAndAnAddition()
    {
        var before = ManifestParser.Parse("App.csproj", """<Project><ItemGroup><PackageReference Include="Serilog" Version="3.0.0" /></ItemGroup></Project>""");
        var after = ManifestParser.Parse("App.csproj", """
            <Project><ItemGroup>
              <PackageReference Include="Serilog">
                <Version>3.1.1</Version>
              </PackageReference>
            </ItemGroup></Project>
            """);

        PackageSetComparer.Compare(before, after).Should().ContainSingle().Which.ChangeType.Should().Be(ChangeType.Upgraded);
    }

    [Fact]
    public void CentralPackageVersions_AreReadFromDirectoryPackagesProps()
    {
        const string props = """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="3.1.1" />
                <GlobalPackageReference Include="StyleCop.Analyzers" Version="1.2.0" />
              </ItemGroup>
            </Project>
            """;

        Pairs(ManifestParser.Parse("Directory.Packages.props", props)).Should().BeEquivalentTo([("Serilog", "3.1.1"), ("StyleCop.Analyzers", "1.2.0")]);
    }

    [Fact]
    public void PackagesConfig_IsParsed()
    {
        const string config = """
            <?xml version="1.0" encoding="utf-8"?>
            <packages>
              <package id="Newtonsoft.Json" version="12.0.3" targetFramework="net48" />
              <package id="log4net" version="2.0.8" targetFramework="net48" />
            </packages>
            """;

        Pairs(ManifestParser.Parse("packages.config", config)).Should().BeEquivalentTo([("Newtonsoft.Json", "12.0.3"), ("log4net", "2.0.8")]);
    }

    [Fact]
    public void Pom_ResolvesPropertiesAndSkipsPluginsRangesSnapshotsAndUnknownProperties()
    {
        const string pom = """
            <project xmlns="http://maven.apache.org/POM/4.0.0">
              <groupId>com.example</groupId><artifactId>app</artifactId><version>1.0.0</version>
              <properties>
                <jackson.version>2.15.2</jackson.version>
                <slf4j.version>${jackson.version}</slf4j.version>
              </properties>
              <dependencyManagement>
                <dependencies>
                  <dependency><groupId>org.slf4j</groupId><artifactId>slf4j-api</artifactId><version>${slf4j.version}</version></dependency>
                </dependencies>
              </dependencyManagement>
              <dependencies>
                <dependency>
                  <groupId>com.fasterxml.jackson.core</groupId>
                  <artifactId>jackson-databind</artifactId>
                  <version>${jackson.version}</version>
                </dependency>
                <dependency><groupId>junit</groupId><artifactId>junit</artifactId><version>4.13.2</version><scope>test</scope></dependency>
                <dependency><groupId>com.example</groupId><artifactId>self</artifactId><version>${project.version}</version></dependency>
                <dependency><groupId>x</groupId><artifactId>ranged</artifactId><version>[1.0,2.0)</version></dependency>
                <dependency><groupId>x</groupId><artifactId>snap</artifactId><version>1.0-SNAPSHOT</version></dependency>
                <dependency><groupId>x</groupId><artifactId>undefined</artifactId><version>${nope}</version></dependency>
                <dependency><groupId>x</groupId><artifactId>managed</artifactId></dependency>
              </dependencies>
              <build><plugins><plugin>
                <artifactId>maven-compiler-plugin</artifactId>
                <dependencies><dependency><groupId>tool</groupId><artifactId>plugin-dep</artifactId><version>1.0</version></dependency></dependencies>
              </plugin></plugins></build>
            </project>
            """;

        var packages = ManifestParser.Parse("pom.xml", pom);

        Pairs(packages).Should().BeEquivalentTo(
        [
            ("org.slf4j:slf4j-api", "2.15.2"),
            ("com.fasterxml.jackson.core:jackson-databind", "2.15.2"),
            ("junit:junit", "4.13.2"),
            ("com.example:self", "1.0.0")
        ]);
        packages.Should().OnlyContain(p => p.Ecosystem == "Maven");
    }

    [Fact]
    public void Requirements_ReadsPinsExtrasAndTheFirstConstraint_IgnoringNoise()
    {
        const string requirements = """
            # comment
            -r other.txt
            requests==2.31.0
            flask[async]>=2.0,<3
            numpy ~= 1.26.0  # inline comment
            pandas==2.1.0 ; python_version >= "3.9"
            git+https://github.com/x/y.git#egg=y
            -e .
            """;

        Pairs(ManifestParser.Parse("requirements.txt", requirements)).Should().BeEquivalentTo(
            [("requests", "2.31.0"), ("flask", "2.0"), ("numpy", "1.26.0"), ("pandas", "2.1.0")]);
    }

    [Fact]
    public void GoMod_ReadsBlockAndSingleRequirements_AndMarksIndirectOnesTransitive()
    {
        const string goMod = """
            module example.com/app

            go 1.22

            require github.com/stretchr/testify v1.9.0

            require (
                github.com/gin-gonic/gin v1.9.1
                golang.org/x/sys v0.15.0 // indirect
            )

            replace example.com/old => ../old
            """;

        var packages = ManifestParser.Parse("go.mod", goMod);

        Pairs(packages).Should().BeEquivalentTo([("github.com/stretchr/testify", "v1.9.0"), ("github.com/gin-gonic/gin", "v1.9.1"), ("golang.org/x/sys", "v0.15.0")]);
        packages.Single(p => p.Name == "golang.org/x/sys").IsDirect.Should().BeFalse();
        packages.Single(p => p.Name == "github.com/gin-gonic/gin").IsDirect.Should().BeTrue();
        packages.Should().OnlyContain(p => p.Ecosystem == "Go");
    }
}

public class MoreLockfileFormatTests
{
    [Fact]
    public void YarnV1_ReadsEntriesWithSeveralSpecifiersAndScopes()
    {
        const string yarn = """
            # THIS IS AN AUTOGENERATED FILE.
            # yarn lockfile v1


            "@types/node@^20.0.0", "@types/node@^20.1.0":
              version "20.1.4"
              resolved "https://registry.yarnpkg.com/@types/node/-/node-20.1.4.tgz"

            lodash@^4.17.20, lodash@^4.17.21:
              version "4.17.21"
              resolved "https://registry.yarnpkg.com/lodash/-/lodash-4.17.21.tgz"
            """;

        var packages = LockfileParser.Parse("yarn.lock", yarn);

        packages.Select(p => (p.Name, p.Version)).Should().BeEquivalentTo([("@types/node", "20.1.4"), ("lodash", "4.17.21")]);
        packages.Should().OnlyContain(p => p.Ecosystem == "npm");
    }

    [Fact]
    public void YarnBerry_ReadsTheColonVersionSyntax_AndSkipsWorkspaces()
    {
        const string yarn = """
            __metadata:
              version: 6

            "lodash@npm:^4.17.21":
              version: 4.17.21
              resolution: "lodash@npm:4.17.21"

            "app@workspace:.":
              version: 0.0.0-use.local
              resolution: "app@workspace:."
            """;

        LockfileParser.Parse("yarn.lock", yarn).Select(p => (p.Name, p.Version)).Should().Equal(("lodash", "4.17.21"));
    }

    [Theory]
    [InlineData("""
        lockfileVersion: '6.0'
        packages:

          /lodash@4.17.21:
            resolution: {integrity: sha512-x}
            dev: false

          /@types/node@20.1.4:
            dev: true

          /react-dom@18.2.0(react@18.2.0):
            peerDependencies: {react: ^18}
        """)]
    [InlineData("""
        lockfileVersion: '9.0'
        packages:

          lodash@4.17.21:
            resolution: {integrity: sha512-x}

          '@types/node@20.1.4':
            resolution: {integrity: sha512-y}

          react-dom@18.2.0:
            resolution: {integrity: sha512-z}

        snapshots:

          lodash@4.17.21: {}
          react-dom@18.2.0(react@18.2.0): {}
        """)]
    public void Pnpm_ReadsThePackagesSection_ForV6AndV9(string lockfile)
    {
        var packages = LockfileParser.Parse("pnpm-lock.yaml", lockfile);

        packages.Select(p => (p.Name, p.Version)).Should().BeEquivalentTo(
            [("lodash", "4.17.21"), ("@types/node", "20.1.4"), ("react-dom", "18.2.0")]);
    }

    [Fact]
    public void PnpmV5_UsesPathStyleKeys()
    {
        const string lockfile = """
            lockfileVersion: 5.4
            packages:

              /lodash/4.17.21:
                dev: false

              /@types/node/20.1.4:
                dev: true
            """;

        LockfileParser.Parse("pnpm-lock.yaml", lockfile).Select(p => (p.Name, p.Version)).Should()
            .BeEquivalentTo([("lodash", "4.17.21"), ("@types/node", "20.1.4")]);
    }

    [Fact]
    public void PipfileLock_ReadsDefaultAndDevelop_SkippingUnversionedEntries()
    {
        const string lockfile = """
            {
              "_meta": { "hash": { "sha256": "x" } },
              "default": { "requests": { "version": "==2.31.0" }, "mylib": { "git": "https://github.com/x/y.git", "ref": "abc" } },
              "develop": { "pytest": { "version": "==7.4.0" } }
            }
            """;

        var packages = LockfileParser.Parse("Pipfile.lock", lockfile);

        packages.Select(p => (p.Name, p.Version)).Should().BeEquivalentTo([("requests", "2.31.0"), ("pytest", "7.4.0")]);
        packages.Should().OnlyContain(p => p.Ecosystem == "pip");
    }

    [Fact]
    public void GoSum_ListsModulesAndIgnoresGoModOnlyHashes()
    {
        const string goSum = """
            github.com/gin-gonic/gin v1.9.1 h1:abc=
            github.com/gin-gonic/gin v1.9.1/go.mod h1:def=
            golang.org/x/sys v0.15.0 h1:ghi=
            golang.org/x/sys v0.14.0/go.mod h1:jkl=
            """;

        var packages = LockfileParser.Parse("go.sum", goSum);

        packages.Select(p => (p.Name, p.Version)).Should().BeEquivalentTo([("github.com/gin-gonic/gin", "v1.9.1"), ("golang.org/x/sys", "v0.15.0")]);
        packages.Should().OnlyContain(p => p.Ecosystem == "Go");
    }

    [Theory]
    [InlineData("Go", "github.com/gin-gonic/gin", "1.9.1", "https://pkg.go.dev/github.com/gin-gonic/gin@v1.9.1")]
    [InlineData("Maven", "org.slf4j:slf4j-api", "2.0.9", "https://central.sonatype.com/artifact/org.slf4j/slf4j-api/2.0.9")]
    public void PackageLinks_CoverGoAndMaven(string ecosystem, string name, string version, string expected)
        => PackageLinks.For(ecosystem, name, version).Should().Be(expected);
}

public sealed class ManifestAnalysisTests : IDisposable
{
    private readonly string _repoDir = Path.Combine(Path.GetTempPath(), "depintel-man-" + Guid.NewGuid().ToString("N"));
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);
    private readonly PrAnalysisOrchestrator _orchestrator;
    private readonly RepositoryScanner _scanner;

    public ManifestAnalysisTests()
    {
        var risk = new RiskEngineService(_graph, NullLogger<RiskEngineService>.Instance);
        _orchestrator = new PrAnalysisOrchestrator(new PrDiffAnalyzer(), risk, _graph,
            NullLogger<PrAnalysisOrchestrator>.Instance);
        _scanner = new RepositoryScanner(new PrDiffAnalyzer(), _graph, NullLogger<RepositoryScanner>.Instance);
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose() => Directory.Delete(_repoDir, recursive: true);

    [Fact]
    public async Task WholeFileComparison_ReadsASingleLinePackageJson_ThatTheDiffParserCannot()
    {
        var file = new PrFileDiff
        {
            Path = "package.json",
            DiffContent = "-{\"dependencies\":{\"express\":\"^4.18.0\"}}\n+{\"dependencies\":{\"express\":\"^4.19.0\"}}",
            BaseContent = """{"dependencies":{"express":"^4.18.0"}}""",
            HeadContent = """{"dependencies":{"express":"^4.19.0"}}"""
        };

        var report = await _orchestrator.AnalyzeAsync([file]);

        var change = report.Changes.Should().ContainSingle().Subject.Change;
        (change.PackageName, change.OldVersion, change.NewVersion).Should().Be(("express", "^4.18.0", "^4.19.0"));
    }

    [Fact]
    public async Task WithoutWholeFiles_TheDiffIsStillUsed()
    {
        var file = new PrFileDiff
        {
            Path = "src/App.csproj",
            DiffContent = string.Join('\n',
                "-    <PackageReference Include=\"Serilog\" Version=\"3.0.0\" />",
                "+    <PackageReference Include=\"Serilog\" Version=\"3.1.1\" />")
        };

        var report = await _orchestrator.AnalyzeAsync([file]);

        report.Changes.Should().ContainSingle().Which.Change.NewVersion.Should().Be("3.1.1");
    }

    [Fact]
    public async Task WhenAFileCannotBeParsedAsAWhole_TheDiffIsUsedAndAWarningIsShown()
    {
        var file = new PrFileDiff
        {
            Path = "src/App.csproj",
            DiffContent = string.Join('\n',
                "-    <PackageReference Include=\"Serilog\" Version=\"3.0.0\" />",
                "+    <PackageReference Include=\"Serilog\" Version=\"3.1.1\" />"),
            BaseContent = "<Project><oops>",
            HeadContent = "<Project><oops>"
        };

        var report = await _orchestrator.AnalyzeAsync([file]);

        report.Changes.Should().ContainSingle().Which.Change.NewVersion.Should().Be("3.1.1");
        report.Warnings.Should().ContainSingle().Which.Should().Contain("could not be parsed as a whole");
    }

    [Fact]
    public async Task NewMavenDependency_InAPom_IsAnalyzed()
    {
        const string before = "<project><dependencies></dependencies></project>";
        const string after = """
            <project><dependencies>
              <dependency><groupId>org.apache.logging.log4j</groupId><artifactId>log4j-core</artifactId><version>2.14.1</version></dependency>
            </dependencies></project>
            """;

        var report = await _orchestrator.AnalyzeAsync([new PrFileDiff { Path = "pom.xml", DiffContent = "", BaseContent = before, HeadContent = after }]);

        var change = report.Changes.Should().ContainSingle().Subject;
        change.Change.Should().Match<DependencyChange>(c => c.Ecosystem == "Maven" && c.PackageName == "org.apache.logging.log4j:log4j-core" && c.ChangeType == ChangeType.Added);
    }

    [Fact]
    public async Task Scanner_ReadsManifestsWhole_IncludingPomsAndSingleLinePackageJson()
    {
        File.WriteAllText(Path.Combine(_repoDir, "pom.xml"),
            "<project><dependencies><dependency><groupId>g</groupId><artifactId>a</artifactId><version>1.2.3</version></dependency></dependencies></project>");
        File.WriteAllText(Path.Combine(_repoDir, "package.json"), """{"dependencies":{"express":"^4.18.0"}}""");

        var result = await _scanner.ScanAsync(new DirectoryFileSource(_repoDir), "repo-1", "My.Repo");

        result.Packages.Should().Be(2);
        (await _graph.GetNodeAsync(NodeIds.For("Maven", "g:a", "1.2.3"))).Should().NotBeNull();
        (await _graph.GetNodeAsync(NodeIds.For("npm", "express", "^4.18.0"))).Should().NotBeNull();
    }
}
