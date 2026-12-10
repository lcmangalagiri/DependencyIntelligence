using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.PrAgent;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.RiskEngine.ApiSurface;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

/// <summary>
/// Builds small real .NET assemblies in memory so the extractor is tested against genuine metadata.
/// </summary>
internal static class TestAssemblies
{
    public static byte[] Build(Action<ModuleBuilder> define, string name = "Lib")
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var module = builder.DefineDynamicModule(name);
        define(module);

        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    public static void Method(TypeBuilder type, string name, MethodAttributes attributes, Type returns, params Type[] parameters)
    {
        var method = type.DefineMethod(name, attributes, returns, parameters);
        var il = method.GetILGenerator();
        if (returns != typeof(void)) il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Version 1 of a library: Widget.Run(string), Widget.Other(), a protected and a private method, a field and a property.
    /// </summary>
    public static byte[] LibraryV1() => Build(module =>
    {
        var widget = module.DefineType("Lib.Widget", TypeAttributes.Public | TypeAttributes.Class);
        Method(widget, "Run", MethodAttributes.Public, typeof(int), typeof(string));
        Method(widget, "Other", MethodAttributes.Public, typeof(void));
        Method(widget, "Guarded", MethodAttributes.Family, typeof(void));
        Method(widget, "Hidden", MethodAttributes.Private, typeof(void));
        widget.CreateType();
    });

    /// <summary>
    /// Version 2: Other() is gone, Run takes an int instead of a string, and NewThing() is added.
    /// </summary>
    public static byte[] LibraryV2() => Build(module =>
    {
        var widget = module.DefineType("Lib.Widget", TypeAttributes.Public | TypeAttributes.Class);
        Method(widget, "Run", MethodAttributes.Public, typeof(int), typeof(int));
        Method(widget, "NewThing", MethodAttributes.Public, typeof(void));
        Method(widget, "Guarded", MethodAttributes.Family, typeof(void));
        widget.CreateType();
    });

    public static byte[] Package(params (string Path, byte[] Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(content);
            }
        }

        return stream.ToArray();
    }
}

public class PublicApiExtractorTests
{
    private static HashSet<string> Extract(byte[] assembly)
    {
        using var stream = new MemoryStream(assembly);
        return PublicApiExtractor.Extract(stream);
    }

    [Fact]
    public void ListsPublicAndProtectedMembers_AndIgnoresPrivateAndInternalOnes()
    {
        var surface = Extract(TestAssemblies.Build(module =>
        {
            var widget = module.DefineType("Lib.Widget", TypeAttributes.Public | TypeAttributes.Class);
            TestAssemblies.Method(widget, "Run", MethodAttributes.Public, typeof(int), typeof(string));
            TestAssemblies.Method(widget, "Make", MethodAttributes.Public | MethodAttributes.Static, typeof(void));
            TestAssemblies.Method(widget, "Guarded", MethodAttributes.Family, typeof(void));
            TestAssemblies.Method(widget, "Hidden", MethodAttributes.Private, typeof(void));
            TestAssemblies.Method(widget, "Internal", MethodAttributes.Assembly, typeof(void));
            widget.DefineField("Count", typeof(int), FieldAttributes.Public);
            widget.DefineField("secret", typeof(int), FieldAttributes.Private);

            var property = widget.DefineProperty("Name", PropertyAttributes.None, typeof(string), null);
            var getter = widget.DefineMethod("get_Name", MethodAttributes.Public | MethodAttributes.SpecialName, typeof(string), Type.EmptyTypes);
            var il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            property.SetGetMethod(getter);

            var inner = widget.DefineNestedType("Inner", TypeAttributes.NestedPublic | TypeAttributes.Class);
            inner.CreateType();
            widget.CreateType();

            var secret = module.DefineType("Lib.Secret", TypeAttributes.NotPublic | TypeAttributes.Class);
            TestAssemblies.Method(secret, "Exposed", MethodAttributes.Public, typeof(void));
            secret.CreateType();
        }));

        surface.Should().Contain("T:Lib.Widget:class");
        surface.Should().Contain("M:Lib.Widget.Run(String):Int32");
        surface.Should().Contain("M:static Lib.Widget.Make():Void");
        surface.Should().Contain("M:Lib.Widget.Guarded():Void", "protected members are part of the API for subclasses");
        surface.Should().Contain("F:Lib.Widget.Count:Int32");
        surface.Should().Contain("P:Lib.Widget.Name():String");
        surface.Should().Contain("T:Lib.Widget+Inner:class");

        surface.Should().NotContain(s => s.Contains("Hidden"));
        surface.Should().NotContain(s => s.Contains("Internal"));
        surface.Should().NotContain(s => s.Contains("secret"));
        surface.Should().NotContain(s => s.Contains("Lib.Secret"), "internal types and their public members are not reachable");
    }

    [Fact]
    public void RecognizesInterfacesEnumsAndBaseTypes()
    {
        var surface = Extract(TestAssemblies.Build(module =>
        {
            var shape = module.DefineType("Lib.IShape", TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
            shape.DefineMethod("Area", MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot,
                typeof(double), Type.EmptyTypes);
            shape.CreateType();

            var color = module.DefineEnum("Lib.Color", TypeAttributes.Public, typeof(int));
            color.DefineLiteral("Red", 0);
            color.CreateType();

            var baseType = module.DefineType("Lib.Base", TypeAttributes.Public | TypeAttributes.Class);
            baseType.CreateType();
            var derived = module.DefineType("Lib.Derived", TypeAttributes.Public | TypeAttributes.Class, baseType);
            derived.CreateType();
        }));

        surface.Should().Contain("T:Lib.IShape:interface");
        surface.Should().Contain("M:Lib.IShape.Area():Double");
        surface.Should().Contain("T:Lib.Color:enum");
        surface.Should().Contain("T:Lib.Derived:class");
        surface.Should().Contain("B:Lib.Derived:Lib.Base");
        surface.Should().NotContain(s => s.StartsWith("B:Lib.Base"), "System.Object is the implicit base of everything");
    }

    [Fact]
    public void RemovedAndChangedMembersAreReported_AddedOnesAreNot()
    {
        var before = Extract(TestAssemblies.LibraryV1());
        var after = Extract(TestAssemblies.LibraryV2());

        var (removed, added) = ApiSurfaceComparison.Diff(before, after);

        removed.Should().Contain("M:Lib.Widget.Other():Void", "removed outright");
        removed.Should().Contain("M:Lib.Widget.Run(String):Int32", "a changed signature removes the old one");
        added.Should().Be(2, "Run(Int32) and NewThing() are new");
        removed.Should().NotContain(s => s.Contains("Guarded"), "unchanged members are not reported");
    }

    [Fact]
    public void IdenticalAssemblies_HaveNoDifferences()
    {
        var (removed, added) = ApiSurfaceComparison.Diff(Extract(TestAssemblies.LibraryV1()), Extract(TestAssemblies.LibraryV1()));

        removed.Should().BeEmpty();
        added.Should().Be(0);
    }

    [Fact]
    public void NativeOrGarbageFiles_ThrowBadImageFormat()
    {
        var act = () => Extract([1, 2, 3, 4, 5, 6, 7, 8]);

        act.Should().Throw<BadImageFormatException>();
    }
}

public class NuGetApiSurfaceComparerTests
{
    private sealed class FakeNuGet(Dictionary<string, byte[]> packages) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);

            return Task.FromResult(packages.TryGetValue(path, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string PackagePath(string id, string version) => $"/v3-flatcontainer/{id}/{version}/{id}.{version}.nupkg";

    private static NuGetApiSurfaceComparer Create(FakeNuGet handler)
        => new(new HttpClient(handler), NullLogger<NuGetApiSurfaceComparer>.Instance);

    private static FakeNuGet TwoVersions(string folderV1 = "lib/net8.0/Lib.dll", string folderV2 = "lib/net8.0/Lib.dll")
        => new(new Dictionary<string, byte[]>
        {
            [PackagePath("lib", "1.0.0")] = TestAssemblies.Package((folderV1, TestAssemblies.LibraryV1())),
            [PackagePath("lib", "2.0.0")] = TestAssemblies.Package((folderV2, TestAssemblies.LibraryV2()))
        });

    [Fact]
    public async Task ComparesTwoPackageVersions_AndReportsRemovedMembers()
    {
        var diff = await Create(TwoVersions()).CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0");

        diff.Should().NotBeNull();
        diff!.IsBreaking.Should().BeTrue();
        diff.Framework.Should().Be("net8.0");
        diff.Removed.Should().Contain("M:Lib.Widget.Other():Void");
    }

    [Fact]
    public async Task PrefersTheNewestSharedFramework()
    {
        var handler = new FakeNuGet(new Dictionary<string, byte[]>
        {
            // netstandard2.0 differs between versions, net8.0 does not: the verdict must come from net8.0
            [PackagePath("lib", "1.0.0")] = TestAssemblies.Package(
                ("lib/netstandard2.0/Lib.dll", TestAssemblies.LibraryV1()), ("lib/net8.0/Lib.dll", TestAssemblies.LibraryV1())),
            [PackagePath("lib", "2.0.0")] = TestAssemblies.Package(
                ("lib/netstandard2.0/Lib.dll", TestAssemblies.LibraryV2()), ("lib/net8.0/Lib.dll", TestAssemblies.LibraryV1()))
        });

        var diff = await Create(handler).CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0");

        diff!.Framework.Should().Be("net8.0");
        diff.IsBreaking.Should().BeFalse();
    }

    [Fact]
    public async Task ReferenceAssembliesWinOverImplementationAssemblies()
    {
        // lib/ has extra public members in v2, ref/ (the real public API) does not
        var handler = new FakeNuGet(new Dictionary<string, byte[]>
        {
            [PackagePath("lib", "1.0.0")] = TestAssemblies.Package(("ref/net8.0/Lib.dll", TestAssemblies.LibraryV1()), ("lib/net8.0/Lib.dll", TestAssemblies.LibraryV1())),
            [PackagePath("lib", "2.0.0")] = TestAssemblies.Package(("ref/net8.0/Lib.dll", TestAssemblies.LibraryV1()), ("lib/net8.0/Lib.dll", TestAssemblies.LibraryV2()))
        });

        var diff = await Create(handler).CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0");

        diff!.IsBreaking.Should().BeFalse();
    }

    [Fact]
    public async Task NoSharedFramework_ReturnsNull()
    {
        var handler = TwoVersions("lib/net48/Lib.dll", "lib/net8.0/Lib.dll");

        (await Create(handler).CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0")).Should().BeNull();
    }

    [Fact]
    public async Task MissingPackage_ReturnsNull()
    {
        var handler = new FakeNuGet([]);

        (await Create(handler).CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0")).Should().BeNull();
    }

    [Fact]
    public async Task NativeOnlyPackage_ReturnsNull()
    {
        var handler = new FakeNuGet(new Dictionary<string, byte[]>
        {
            [PackagePath("lib", "1.0.0")] = TestAssemblies.Package(("lib/net8.0/Lib.dll", [1, 2, 3, 4])),
            [PackagePath("lib", "2.0.0")] = TestAssemblies.Package(("lib/net8.0/Lib.dll", [1, 2, 3, 4]))
        });

        (await Create(handler).CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0")).Should().BeNull();
    }

    [Fact]
    public async Task OtherEcosystems_SameVersions_AndVersionRanges_AreSkippedWithoutNetworkCalls()
    {
        var handler = TwoVersions();
        var sut = Create(handler);

        (await sut.CompareAsync("npm", "Lib", "1.0.0", "2.0.0")).Should().BeNull();
        (await sut.CompareAsync("NuGet", "Lib", "1.0.0", "1.0.0")).Should().BeNull();
        (await sut.CompareAsync("NuGet", "Lib", "1.0.0", "[2.0.0, 3.0.0)")).Should().BeNull();
        (await sut.CompareAsync("NuGet", "Lib", "1.0.0", "*")).Should().BeNull();

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task NormalizesVersionsAndLowercasesIds()
    {
        var handler = TwoVersions();

        // 1.0 and 2.0.0.0 both normalize to the form NuGet's flat container uses
        var diff = await Create(handler).CompareAsync("NuGet", "LIB", "^1.0", "2.0.0.0");

        diff.Should().NotBeNull();
        handler.Requests.Should().Equal(PackagePath("lib", "1.0.0"), PackagePath("lib", "2.0.0"));
    }

    [Fact]
    public async Task DownloadsEachPackageVersionOnce()
    {
        var handler = TwoVersions();
        var sut = Create(handler);

        await sut.CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0");
        await sut.CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0");

        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Budget_LimitsHowManyComparisonsRun()
    {
        var handler = TwoVersions();
        var budgeted = new BudgetedApiSurfaceComparer(Create(handler), budget: 1);

        (await budgeted.CompareAsync("NuGet", "Lib", "1.0.0", "2.0.0")).Should().NotBeNull();
        (await budgeted.CompareAsync("NuGet", "Other", "1.0.0", "2.0.0")).Should().BeNull();

        budgeted.Skipped.Should().Be(1);
        handler.Requests.Should().OnlyContain(r => r.Contains("/lib/"), "the over-budget package was never fetched");
    }
}

public class ApiAwareRiskTests
{
    private readonly KnowledgeGraphService _graph = new(NullLogger<KnowledgeGraphService>.Instance);

    private sealed class StubComparer(ApiSurfaceDiff? diff, bool throws = false) : IApiSurfaceComparer
    {
        public int Calls { get; private set; }

        public Task<ApiSurfaceDiff?> CompareAsync(string ecosystem, string package, string fromVersion, string toVersion)
        {
            Calls++;
            if (throws) throw new HttpRequestException("offline");
            return Task.FromResult(diff);
        }
    }

    private static ApiSurfaceDiff Breaking(params string[] removed) => new() { Removed = removed, Framework = "net8.0" };

    private static ApiSurfaceDiff Compatible() => new() { Removed = [], AddedCount = 3, Framework = "net8.0" };

    private async Task<RiskEngineService> EngineAsync(IApiSurfaceComparer? comparer, string? ecosystem = "NuGet")
    {
        await _graph.AddNodeAsync(new DependencyNode { Id = "pkg", Name = "Pkg", Version = "1.0.0", Ecosystem = ecosystem, LastUpdated = DateTimeOffset.UtcNow });
        return new RiskEngineService(_graph, null, NullLogger<RiskEngineService>.Instance, apiSurfaceComparer: comparer);
    }

    [Fact]
    public async Task MajorBumpWithNoRemovedApi_IsLessRisky_ButStillFlaggedAsMajor()
    {
        var sut = await EngineAsync(new StubComparer(Compatible()));

        var risk = await sut.ComputeRiskAsync("pkg", "2.0.0");

        risk.BreakingChangeRisk.Should().Be(0.3);
        risk.MajorVersionBump.Should().BeTrue();
        risk.ApiBreaking.Should().BeFalse();
        risk.RiskFactors.Should().Contain(f => f.Contains("no public API members were removed or changed") && f.Contains("net8.0"));
        risk.RiskFactors.Should().NotContain("Major version bump detected");
    }

    [Fact]
    public async Task PatchThatRemovedApi_IsTreatedAsBreaking_WithExamples()
    {
        var sut = await EngineAsync(new StubComparer(Breaking("M:static Ns.Tools.Do(String):Int32", "T:Ns.Gone:class")));

        var risk = await sut.ComputeRiskAsync("pkg", "1.0.1");

        risk.BreakingChangeRisk.Should().Be(0.9);
        risk.MajorVersionBump.Should().BeFalse();
        risk.ApiBreaking.Should().BeTrue();
        risk.RiskFactors.Should().Contain(f => f.Contains("2 member(s) removed or changed") && f.Contains("type Ns.Gone") && f.Contains("Ns.Tools.Do(String)"));
    }

    [Fact]
    public async Task WhenTheComparisonIsImpossible_TheVersionHeuristicStillApplies()
    {
        var sut = await EngineAsync(new StubComparer(null));

        var risk = await sut.ComputeRiskAsync("pkg", "2.0.0");

        risk.BreakingChangeRisk.Should().Be(0.9);
        risk.ApiBreaking.Should().BeNull();
        risk.RiskFactors.Should().Contain("Major version bump detected");
    }

    [Fact]
    public async Task ComparerFailures_NeverBreakScoring()
    {
        var sut = await EngineAsync(new StubComparer(null, throws: true));

        var risk = await sut.ComputeRiskAsync("pkg", "2.0.0");

        risk.BreakingChangeRisk.Should().Be(0.9);
    }

    [Fact]
    public async Task NodesWithoutAnEcosystem_AreNotCompared()
    {
        var comparer = new StubComparer(Compatible());
        var sut = await EngineAsync(comparer, ecosystem: null);

        await sut.ComputeRiskAsync("pkg", "2.0.0");

        comparer.Calls.Should().Be(0);
    }

    // ── what the merge signal does with this evidence ───────

    private static AnalyzedChange Analyzed(bool major, bool? apiBreaking) => new()
    {
        Change = new DependencyChange { PackageName = "pkg", Ecosystem = "NuGet", ChangeType = ChangeType.Upgraded, OldVersion = "1.0.0", NewVersion = "2.0.0" },
        Risk = new RiskScore { Id = "r", TargetNodeId = "pkg", MajorVersionBump = major, ApiBreaking = apiBreaking, BreakingChangeRisk = major ? 0.3 : 0.1 }
    };

    [Fact]
    public void MajorBumpStillNeedsReview_EvenWhenNoApiWasRemoved()
    {
        var (signal, reasons) = PrAnalysisOrchestrator.DetermineMergeSignal([Analyzed(major: true, apiBreaking: false)], RiskLevel.Low, false, new PrPolicy());

        signal.Should().Be(MergeSignal.NeedsReview);
        reasons.Should().Contain(r => r.Contains("major version bump"));
    }

    [Fact]
    public void RemovedApi_NeedsReview_EvenOnAPatchVersion()
    {
        var (signal, reasons) = PrAnalysisOrchestrator.DetermineMergeSignal([Analyzed(major: false, apiBreaking: true)], RiskLevel.Low, false, new PrPolicy());

        signal.Should().Be(MergeSignal.NeedsReview);
        reasons.Should().Contain(r => r.Contains("public API"));
    }

    [Fact]
    public void CompatibleMinorUpgrade_IsLowRisk()
    {
        PrAnalysisOrchestrator.DetermineMergeSignal([Analyzed(major: false, apiBreaking: false)], RiskLevel.Low, false, new PrPolicy())
            .Signal.Should().Be(MergeSignal.LowRisk);
    }

    [Fact]
    public void PolicyDefaults_EnableApiDiffWithABudget()
    {
        var policy = new PolicyFile().ToPolicy();

        policy.ApiDiffEnabled.Should().BeTrue();
        policy.ApiDiffMaxPackages.Should().Be(25);
    }
}
