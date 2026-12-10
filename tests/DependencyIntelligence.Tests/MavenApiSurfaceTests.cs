using System.Net;
using System.Text;
using DependencyIntelligence.RiskEngine.ApiSurface;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DependencyIntelligence.Tests;

/// <summary>
/// Writes minimal but valid Java class files (JVMS chapter 4) so the extractor is tested on real bytes.
/// </summary>
internal sealed class ClassFileBuilder
{
    public const ushort Public = 0x0001, Private = 0x0002, Protected = 0x0004, Static = 0x0008, Bridge = 0x0040,
        Interface = 0x0200, Abstract = 0x0400, Synthetic = 0x1000, Enum = 0x4000;

    private readonly List<byte[]> _pool = [];
    private readonly Dictionary<string, ushort> _utf8 = [];
    private readonly Dictionary<string, ushort> _classes = [];

    private readonly string _name;
    private readonly ushort _access;
    private readonly string? _super;
    private readonly List<string> _interfaces = [];
    private readonly List<(ushort Access, string Name, string Descriptor)> _fields = [];
    private readonly List<(ushort Access, string Name, string Descriptor)> _methods = [];

    public ClassFileBuilder(string name, ushort access, string? super = "java/lang/Object")
    {
        _name = name;
        _access = access;
        _super = super;
    }

    public ClassFileBuilder Implements(string iface) { _interfaces.Add(iface); return this; }
    public ClassFileBuilder Field(ushort access, string name, string descriptor) { _fields.Add((access, name, descriptor)); return this; }
    public ClassFileBuilder Method(ushort access, string name, string descriptor) { _methods.Add((access, name, descriptor)); return this; }

    private ushort Utf8(string value)
    {
        if (_utf8.TryGetValue(value, out var existing)) return existing;

        var bytes = Encoding.UTF8.GetBytes(value);
        var entry = new byte[3 + bytes.Length];
        entry[0] = 1;
        entry[1] = (byte)(bytes.Length >> 8);
        entry[2] = (byte)bytes.Length;
        bytes.CopyTo(entry, 3);
        _pool.Add(entry);
        return _utf8[value] = (ushort)_pool.Count;
    }

    private ushort Class(string name)
    {
        if (_classes.TryGetValue(name, out var existing)) return existing;

        var nameIndex = Utf8(name);
        _pool.Add([7, (byte)(nameIndex >> 8), (byte)nameIndex]);
        return _classes[name] = (ushort)_pool.Count;
    }

    public byte[] Build()
    {
        // Register everything first so the pool is complete before it is written
        var thisIndex = Class(_name);
        var superIndex = _super is null ? (ushort)0 : Class(_super);
        var interfaceIndexes = _interfaces.Select(Class).ToList();
        var fieldEntries = _fields.Select(f => (f.Access, Name: Utf8(f.Name), Descriptor: Utf8(f.Descriptor))).ToList();
        var methodEntries = _methods.Select(m => (m.Access, Name: Utf8(m.Name), Descriptor: Utf8(m.Descriptor))).ToList();

        using var stream = new MemoryStream();
        void U2(int value) { stream.WriteByte((byte)(value >> 8)); stream.WriteByte((byte)value); }

        stream.Write([0xCA, 0xFE, 0xBA, 0xBE]);
        U2(0); // minor
        U2(52); // major (Java 8)
        U2(_pool.Count + 1);
        foreach (var entry in _pool) stream.Write(entry);

        U2(_access);
        U2(thisIndex);
        U2(superIndex);
        U2(interfaceIndexes.Count);
        foreach (var index in interfaceIndexes) U2(index);

        foreach (var members in new[] { fieldEntries, methodEntries })
        {
            U2(members.Count);
            foreach (var (access, name, descriptor) in members)
            {
                U2(access);
                U2(name);
                U2(descriptor);
                U2(0); // attributes
            }
        }

        U2(0); // class attributes
        return stream.ToArray();
    }

    public static byte[] Jar(params (string Path, byte[] Content)[] files) => TestAssemblies.Package(files);

    public static (string Path, byte[] Content) Entry(ClassFileBuilder builder) => (builder.EntryPath, builder.Build());

    private string EntryPath => _name + ".class";
}

public class JavaClassApiExtractorTests
{
    private static HashSet<string> Extract(params ClassFileBuilder[] classes)
    {
        var surface = new HashSet<string>();
        foreach (var builder in classes)
            JavaClassApiExtractor.Extract(builder.Build(), surface);
        return surface;
    }

    [Fact]
    public void ListsPublicAndProtectedMembers_RenderingDescriptorsReadably()
    {
        var surface = Extract(new ClassFileBuilder("com/acme/Widget", ClassFileBuilder.Public)
            .Method(ClassFileBuilder.Public, "run", "(Ljava/lang/String;I[J)Z")
            .Method(ClassFileBuilder.Public | ClassFileBuilder.Static, "make", "()Lcom/acme/Widget;")
            .Method(ClassFileBuilder.Public, "<init>", "([[Ljava/lang/String;)V")
            .Method(ClassFileBuilder.Protected, "guarded", "()V")
            .Method(ClassFileBuilder.Private, "hidden", "()V")
            .Method(0, "packagePrivate", "()V")
            .Field(ClassFileBuilder.Public | ClassFileBuilder.Static, "COUNT", "I")
            .Field(ClassFileBuilder.Private, "secret", "I"));

        surface.Should().Contain("T:com.acme.Widget:class");
        surface.Should().Contain("M:com.acme.Widget.run(java.lang.String,int,long[]):boolean");
        surface.Should().Contain("M:static com.acme.Widget.make():com.acme.Widget");
        surface.Should().Contain("M:com.acme.Widget.<init>(java.lang.String[][]):void");
        surface.Should().Contain("M:com.acme.Widget.guarded():void");
        surface.Should().Contain("F:static com.acme.Widget.COUNT:int");
        surface.Should().NotContain(s => s.Contains("hidden") || s.Contains("packagePrivate") || s.Contains("secret"));
    }

    [Fact]
    public void IgnoresNonPublicSyntheticBridgeAnonymousInternalAndModuleClasses()
    {
        var surface = Extract(
            new ClassFileBuilder("com/acme/Hidden", 0).Method(ClassFileBuilder.Public, "m", "()V"),
            new ClassFileBuilder("com/acme/Outer$1", ClassFileBuilder.Public).Method(ClassFileBuilder.Public, "m", "()V"),
            new ClassFileBuilder("com/acme/internal/Impl", ClassFileBuilder.Public).Method(ClassFileBuilder.Public, "m", "()V"),
            new ClassFileBuilder("module-info", ClassFileBuilder.Public),
            new ClassFileBuilder("com/acme/Api", ClassFileBuilder.Public)
                .Method(ClassFileBuilder.Public | ClassFileBuilder.Bridge | ClassFileBuilder.Synthetic, "bridge", "()Ljava/lang/Object;")
                .Method(ClassFileBuilder.Public | ClassFileBuilder.Synthetic, "lambda$0", "()V")
                .Method(ClassFileBuilder.Public | ClassFileBuilder.Static, "<clinit>", "()V"));

        surface.Should().BeEquivalentTo(["T:com.acme.Api:class"]);
    }

    [Fact]
    public void RecognizesKindsSuperclassesAndInterfaces()
    {
        var surface = Extract(
            new ClassFileBuilder("com/acme/Shape", ClassFileBuilder.Public | ClassFileBuilder.Interface | ClassFileBuilder.Abstract)
                .Method(ClassFileBuilder.Public | ClassFileBuilder.Abstract, "area", "()D"),
            new ClassFileBuilder("com/acme/Color", ClassFileBuilder.Public | ClassFileBuilder.Enum, "java/lang/Enum"),
            new ClassFileBuilder("com/acme/Square", ClassFileBuilder.Public, "com/acme/Base").Implements("com/acme/Shape"));

        surface.Should().Contain("T:com.acme.Shape:interface");
        surface.Should().Contain("M:com.acme.Shape.area():double");
        surface.Should().Contain("T:com.acme.Color:enum");
        surface.Should().Contain("T:com.acme.Square:class");
        surface.Should().Contain("B:com.acme.Square:com.acme.Base");
        surface.Should().Contain("I:com.acme.Square:com.acme.Shape");
        surface.Should().NotContain(s => s.StartsWith("B:com.acme.Color"), "java.lang.Enum is implicit");
    }

    [Fact]
    public void NotAClassFile_ThrowsInvalidData()
    {
        var act = () => JavaClassApiExtractor.Extract([1, 2, 3, 4, 5, 6, 7, 8], []);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void TruncatedClassFile_ThrowsInvalidData()
    {
        var bytes = new ClassFileBuilder("com/acme/A", ClassFileBuilder.Public).Method(ClassFileBuilder.Public, "m", "()V").Build();

        var act = () => JavaClassApiExtractor.Extract(bytes[..(bytes.Length / 2)], []);

        act.Should().Throw<InvalidDataException>();
    }
}

public class SupertypeClosureTests
{
    [Fact]
    public void InterfaceInheritedThroughAParent_IsNotAnInterfaceLoss()
    {
        // 1.0: Adapter implements Sortable directly. 2.0: Adapter implements Orderable, which extends Sortable.
        var before = new HashSet<string> { "T:Lib.Adapter:class", "T:Lib.Sortable:interface", "T:Lib.Orderable:interface", "I:Lib.Adapter:Lib.Sortable" };
        var after = new HashSet<string> { "T:Lib.Adapter:class", "T:Lib.Sortable:interface", "T:Lib.Orderable:interface", "I:Lib.Adapter:Lib.Orderable", "I:Lib.Orderable:Lib.Sortable" };
        SupertypeClosure.Apply(before);
        SupertypeClosure.Apply(after);

        var (removed, _) = ApiSurfaceComparison.Diff(before, after);

        removed.Should().BeEmpty();
        after.Should().Contain("S:Lib.Adapter:Lib.Sortable").And.Contain("S:Lib.Adapter:Lib.Orderable");
    }

    [Fact]
    public void ReallyLosingASupertype_IsStillReported()
    {
        var before = new HashSet<string> { "T:Lib.A:class", "B:Lib.A:Lib.Base", "T:Lib.Base:class" };
        var after = new HashSet<string> { "T:Lib.A:class", "T:Lib.Base:class" };
        SupertypeClosure.Apply(before);
        SupertypeClosure.Apply(after);

        ApiSurfaceComparison.Diff(before, after).Removed.Should().Equal("S:Lib.A:Lib.Base");
    }

    [Fact]
    public void GenericArgumentsAreDroppedFromSupertypeNames()
    {
        var surface = new HashSet<string> { "T:Lib.A:class", "B:Lib.A:Lib.Base`1<System.String>", "T:Lib.Base`1:class" };

        SupertypeClosure.Apply(surface);

        surface.Should().Contain("S:Lib.A:Lib.Base`1");
    }

    [Fact]
    public void AMemberMovedUpToAParent_IsNotReportedAsRemoved()
    {
        var before = new HashSet<string>
        {
            "T:Lib.Child:class", "T:Lib.Parent:class", "S:Lib.Child:Lib.Parent", "M:Lib.Child.Run():Void"
        };
        var after = new HashSet<string>
        {
            "T:Lib.Child:class", "T:Lib.Parent:class", "S:Lib.Child:Lib.Parent", "M:Lib.Parent.Run():Void"
        };

        ApiSurfaceComparison.Diff(before, after).Removed.Should().BeEmpty();
    }

    [Fact]
    public void AMemberThatReallyDisappeared_IsStillReported_AndAStaticOneIsMatchedAsStatic()
    {
        var before = new HashSet<string>
        {
            "T:Lib.Child:class", "T:Lib.Parent:class", "S:Lib.Child:Lib.Parent", "M:Lib.Child.Gone():Void", "M:static Lib.Child.Make():Void"
        };
        var after = new HashSet<string>
        {
            "T:Lib.Child:class", "T:Lib.Parent:class", "S:Lib.Child:Lib.Parent", "M:Lib.Parent.Make():Void" // instance, not static
        };

        ApiSurfaceComparison.Diff(before, after).Removed.Should().BeEquivalentTo(["M:Lib.Child.Gone():Void", "M:static Lib.Child.Make():Void"]);
    }
}

public class MavenApiSurfaceComparerTests
{
    private sealed class FakeCentral(Dictionary<string, byte[]> jars) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            return Task.FromResult(jars.TryGetValue(path, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string JarPath(string version) => $"/maven2/com/acme/lib/{version}/lib-{version}.jar";

    private static ClassFileBuilder Widget(params (ushort Access, string Name, string Descriptor)[] methods)
    {
        var builder = new ClassFileBuilder("com/acme/Widget", ClassFileBuilder.Public);
        foreach (var (access, name, descriptor) in methods) builder.Method(access, name, descriptor);
        return builder;
    }

    private static FakeCentral Central() => new(new Dictionary<string, byte[]>
    {
        [JarPath("1.0.0")] = ClassFileBuilder.Jar(
            ClassFileBuilder.Entry(Widget((ClassFileBuilder.Public, "run", "(Ljava/lang/String;)I"), (ClassFileBuilder.Public, "other", "()V")))),
        [JarPath("2.0.0")] = ClassFileBuilder.Jar(
            ClassFileBuilder.Entry(Widget((ClassFileBuilder.Public, "run", "(I)I"), (ClassFileBuilder.Public, "fresh", "()V"))),
            ("META-INF/versions/9/com/acme/Widget.class", Widget((ClassFileBuilder.Public, "ignored", "()V")).Build()))
    });

    private static MavenApiSurfaceComparer Create(FakeCentral handler)
        => new(new HttpClient(handler), NullLogger<MavenApiSurfaceComparer>.Instance);

    [Fact]
    public async Task ComparesTwoJars_AndReportsRemovedAndChangedMembers()
    {
        var diff = await Create(Central()).CompareAsync("Maven", "com.acme:lib", "1.0.0", "2.0.0");

        diff.Should().NotBeNull();
        diff!.IsBreaking.Should().BeTrue();
        diff.Removed.Should().Contain("M:com.acme.Widget.other():void");
        diff.Removed.Should().Contain("M:com.acme.Widget.run(java.lang.String):int", "a changed signature removes the old one");
        diff.Removed.Should().NotContain(s => s.Contains("ignored"));
        diff.AddedCount.Should().Be(2, "run(int) and fresh()");
    }

    [Fact]
    public async Task BuildsTheMavenCentralUrlFromTheCoordinates()
    {
        var handler = Central();

        await Create(handler).CompareAsync("Maven", "com.acme:lib", "1.0.0", "2.0.0");

        handler.Requests.Should().Equal(JarPath("1.0.0"), JarPath("2.0.0"));
    }

    [Theory]
    [InlineData("NuGet", "com.acme:lib", "1.0.0", "2.0.0")]
    [InlineData("Maven", "not-coordinates", "1.0.0", "2.0.0")]
    [InlineData("Maven", "com.acme:lib", "1.0.0", "1.0.0")]
    [InlineData("Maven", "com.acme:lib", "1.0.0", "[2.0,3.0)")]
    [InlineData("Maven", "com.acme:lib", "1.0.0", "2.0.0-SNAPSHOT")]
    [InlineData("Maven", "com.acme:lib", "1.0.0", "${version}")]
    public async Task UnsupportedRequests_AreSkippedWithoutNetworkCalls(string ecosystem, string package, string from, string to)
    {
        var handler = Central();

        (await Create(handler).CompareAsync(ecosystem, package, from, to)).Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingJar_ReturnsNull()
    {
        (await Create(new FakeCentral([])).CompareAsync("Maven", "com.acme:lib", "1.0.0", "2.0.0")).Should().BeNull();
    }

    [Fact]
    public async Task JarWithoutClasses_ReturnsNull()
    {
        var handler = new FakeCentral(new Dictionary<string, byte[]>
        {
            [JarPath("1.0.0")] = ClassFileBuilder.Jar(("README.txt", [1])),
            [JarPath("2.0.0")] = ClassFileBuilder.Jar(("README.txt", [1]))
        });

        (await Create(handler).CompareAsync("Maven", "com.acme:lib", "1.0.0", "2.0.0")).Should().BeNull();
    }

    [Fact]
    public async Task ACorruptClassFile_DoesNotLoseTheRestOfTheComparison()
    {
        var handler = new FakeCentral(new Dictionary<string, byte[]>
        {
            [JarPath("1.0.0")] = ClassFileBuilder.Jar(ClassFileBuilder.Entry(Widget((ClassFileBuilder.Public, "run", "()V"))), ("com/acme/Broken.class", [1, 2, 3])),
            [JarPath("2.0.0")] = ClassFileBuilder.Jar(ClassFileBuilder.Entry(Widget((ClassFileBuilder.Public, "run", "()V"))), ("com/acme/Broken.class", [1, 2, 3]))
        });

        var diff = await Create(handler).CompareAsync("Maven", "com.acme:lib", "1.0.0", "2.0.0");

        diff.Should().NotBeNull();
        diff!.IsBreaking.Should().BeFalse();
    }

    [Fact]
    public async Task Composite_AsksEachComparerAndStopsAtTheFirstAnswer()
    {
        var maven = Create(Central());
        var nuget = new NuGetApiSurfaceComparer(new HttpClient(new FakeCentral([])), NullLogger<NuGetApiSurfaceComparer>.Instance);
        var composite = new CompositeApiSurfaceComparer(nuget, maven);

        (await composite.CompareAsync("Maven", "com.acme:lib", "1.0.0", "2.0.0")).Should().NotBeNull();
        (await composite.CompareAsync("npm", "x", "1.0.0", "2.0.0")).Should().BeNull();
    }
}
