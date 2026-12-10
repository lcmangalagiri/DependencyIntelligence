using DependencyIntelligence.PrAgent;
using FluentAssertions;
using Xunit;

namespace DependencyIntelligence.Tests;

public class PrDiffAnalyzerTests
{
    private readonly PrDiffAnalyzer _sut = new();

    // ══════════════════════════════════════════
    // NuGet (.csproj)
    // ══════════════════════════════════════════

    [Fact]
    public void NuGet_DetectsAddedPackage()
    {
        var diff = """
         <ItemGroup>
        +    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
         </ItemGroup>
        """;

        var changes = _sut.AnalyzeDiff("src/App.csproj", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("Newtonsoft.Json");
        changes[0].NewVersion.Should().Be("13.0.3");
        changes[0].ChangeType.Should().Be(ChangeType.Added);
        changes[0].Ecosystem.Should().Be("NuGet");
    }

    [Fact]
    public void NuGet_DetectsVersionUpgrade()
    {
        var diff = """
         <ItemGroup>
        -    <PackageReference Include="Newtonsoft.Json" Version="12.0.3" />
        +    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
         </ItemGroup>
        """;

        var changes = _sut.AnalyzeDiff("src/App.csproj", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("Newtonsoft.Json");
        changes[0].OldVersion.Should().Be("12.0.3");
        changes[0].NewVersion.Should().Be("13.0.3");
        changes[0].ChangeType.Should().Be(ChangeType.Upgraded);
    }

    [Fact]
    public void NuGet_DetectsRemovedPackage()
    {
        var diff = """
         <ItemGroup>
        -    <PackageReference Include="Moq" Version="4.18.0" />
         </ItemGroup>
        """;

        var changes = _sut.AnalyzeDiff("src/App.csproj", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("Moq");
        changes[0].ChangeType.Should().Be(ChangeType.Removed);
    }

    // ══════════════════════════════════════════
    // Cargo (Cargo.toml)
    // ══════════════════════════════════════════

    [Fact]
    public void Cargo_DetectsSimpleVersionAdd()
    {
        var diff = """
         [dependencies]
         serde = "1.0"
        +tokio = "1.35"
        """;

        var changes = _sut.AnalyzeDiff("Cargo.toml", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("tokio");
        changes[0].NewVersion.Should().Be("1.35");
        changes[0].Ecosystem.Should().Be("Cargo");
        changes[0].ChangeType.Should().Be(ChangeType.Added);
    }

    [Fact]
    public void Cargo_DetectsInlineTableVersion()
    {
        var diff = """
         [dependencies]
        +reqwest = { version = "0.11", features = ["json"] }
        """;

        var changes = _sut.AnalyzeDiff("Cargo.toml", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("reqwest");
        changes[0].NewVersion.Should().Be("0.11");
        changes[0].Ecosystem.Should().Be("Cargo");
    }

    [Fact]
    public void Cargo_DetectsDottedKeyVersion()
    {
        var diff = """
         [dependencies]
        -clap.version = "4.4"
        +clap.version = "4.5"
        """;

        var changes = _sut.AnalyzeDiff("Cargo.toml", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("clap");
        changes[0].OldVersion.Should().Be("4.4");
        changes[0].NewVersion.Should().Be("4.5");
        changes[0].ChangeType.Should().Be(ChangeType.Upgraded);
    }

    [Fact]
    public void Cargo_DetectsDevDependencies()
    {
        var diff = """
         [dev-dependencies]
        +criterion = "0.5"
        """;

        var changes = _sut.AnalyzeDiff("Cargo.toml", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("criterion");
        changes[0].Ecosystem.Should().Be("Cargo");
    }

    [Fact]
    public void Cargo_IgnoresNonDependencySections()
    {
        var diff = """
         [package]
        +name = "my-app"
        +version = "0.1.0"
        """;

        var changes = _sut.AnalyzeDiff("Cargo.toml", diff);

        changes.Should().BeEmpty();
    }

    // ══════════════════════════════════════════
    // vcpkg (vcpkg.json)
    // ══════════════════════════════════════════

    [Fact]
    public void Vcpkg_DetectsSimpleStringDependency()
    {
        var diff = """
         "dependencies": [
             "zlib",
        +    "openssl",
         ]
        """;

        var changes = _sut.AnalyzeDiff("vcpkg.json", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("openssl");
        changes[0].Ecosystem.Should().Be("vcpkg");
    }

    // ══════════════════════════════════════════
    // Conan (conanfile.txt)
    // ══════════════════════════════════════════

    [Fact]
    public void Conan_DetectsRequiresChange()
    {
        var diff = """
         [requires]
        -boost/1.82.0
        +boost/1.84.0
        """;

        var changes = _sut.AnalyzeDiff("conanfile.txt", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("boost");
        changes[0].OldVersion.Should().Be("1.82.0");
        changes[0].NewVersion.Should().Be("1.84.0");
        changes[0].Ecosystem.Should().Be("Conan");
        changes[0].ChangeType.Should().Be(ChangeType.Upgraded);
    }

    // ══════════════════════════════════════════
    // CMake (CMakeLists.txt)
    // ══════════════════════════════════════════

    [Fact]
    public void CMake_DetectsFindPackage()
    {
        var diff = """
        +find_package(OpenSSL 3.0 REQUIRED)
        """;

        var changes = _sut.AnalyzeDiff("CMakeLists.txt", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("OpenSSL");
        changes[0].NewVersion.Should().Be("3.0");
        changes[0].Ecosystem.Should().Be("CMake");
    }

    [Fact]
    public void CMake_DetectsFetchContent()
    {
        var diff = """
        +FetchContent_Declare(googletest GIT_TAG v1.14.0)
        """;

        var changes = _sut.AnalyzeDiff("CMakeLists.txt", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("googletest");
        changes[0].NewVersion.Should().Be("v1.14.0");
        changes[0].Ecosystem.Should().Be("CMake-FetchContent");
    }

    // ══════════════════════════════════════════
    // npm (package.json)
    // ══════════════════════════════════════════

    [Fact]
    public void Npm_DetectsAddedDependency()
    {
        var diff = """
         "dependencies": {
             "react": "^18.0.0",
        +    "axios": "^1.6.0"
         }
        """;

        var changes = _sut.AnalyzeDiff("package.json", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("axios");
        changes[0].Ecosystem.Should().Be("npm");
    }

    // ══════════════════════════════════════════
    // pip (requirements.txt)
    // ══════════════════════════════════════════

    [Fact]
    public void Pip_DetectsVersionChange()
    {
        var diff = """
        -requests==2.28.0
        +requests==2.31.0
        """;

        var changes = _sut.AnalyzeDiff("requirements.txt", diff);

        changes.Should().HaveCount(1);
        changes[0].PackageName.Should().Be("requests");
        changes[0].Ecosystem.Should().Be("pip");
        changes[0].ChangeType.Should().Be(ChangeType.Upgraded);
    }

    // ══════════════════════════════════════════
    // IsDependencyFile detection
    // ══════════════════════════════════════════

    [Theory]
    [InlineData("src/App.csproj", true)]
    [InlineData("drivers/Core.vcxproj", true)]
    [InlineData("Cargo.toml", true)]
    [InlineData("vcpkg.json", true)]
    [InlineData("conanfile.txt", true)]
    [InlineData("conanfile.py", true)]
    [InlineData("CMakeLists.txt", true)]
    [InlineData("package.json", true)]
    [InlineData("requirements.txt", true)]
    [InlineData("Directory.Packages.props", true)]
    [InlineData("src/main.rs", false)]
    [InlineData("README.md", false)]
    [InlineData("Dockerfile", false)]
    public void IsDependencyFile_CorrectlyIdentifies(string path, bool expected)
    {
        PrDiffAnalyzer.IsDependencyFile(path).Should().Be(expected);
    }

    // ══════════════════════════════════════════
    // Edge cases
    // ══════════════════════════════════════════

    [Fact]
    public void EmptyDiff_ReturnsNoChanges()
    {
        var changes = _sut.AnalyzeDiff("src/App.csproj", "");
        changes.Should().BeEmpty();
    }

    [Fact]
    public void UnknownFileType_ReturnsNoChanges()
    {
        var changes = _sut.AnalyzeDiff("Makefile", "+something = value");
        changes.Should().BeEmpty();
    }
}
