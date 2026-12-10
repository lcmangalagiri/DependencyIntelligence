using DependencyIntelligence.Core.Interfaces;
using DependencyIntelligence.KnowledgeGraph;
using DependencyIntelligence.RiskEngine;
using DependencyIntelligence.RiskEngine.ApiSurface;
using DependencyIntelligence.RiskEngine.Evaluation;
using Microsoft.Extensions.Logging.Abstractions;

// Usage: dotnet run --project tools/DependencyIntelligence.Benchmark -- <dataset.jsonl> [--misses] [--api-diff]
//        dotnet run --project tools/DependencyIntelligence.Benchmark -- compare <NuGet package or Maven group:artifact> <from> <to>
// See benchmarks/README.md for the dataset format and how to build a real one.
// --api-diff also judges the public-API comparison (NuGet and Maven rows; downloads packages from nuget.org and Maven Central).
// compare prints what changed in the public API of one package between two versions.

if (args.Length >= 4 && args[0] == "compare")
{
    // "group:artifact" names a Maven artifact; anything else is a NuGet package id
    var ecosystem = args[1].Contains(':') ? "Maven" : "NuGet";
    var diff = await CreateComparer().CompareAsync(ecosystem, args[1], args[2], args[3]);
    if (diff is null)
    {
        Console.WriteLine("The comparison could not be made (package or version not found, no shared target framework, or no managed assembly).");
        return 1;
    }

    Console.WriteLine($"{args[1]} {args[2]} -> {args[3]} ({diff.Framework}): {diff.Removed.Count} removed or changed, {diff.AddedCount} added");
    foreach (var removed in diff.Removed.Take(40))
        Console.WriteLine($"  - {removed}");
    if (diff.Removed.Count > 40)
        Console.WriteLine($"  ... and {diff.Removed.Count - 40} more");
    return 0;
}

if (args.Length == 0 || args[0].StartsWith("--") || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: DependencyIntelligence.Benchmark <dataset.jsonl> [--misses] [--api-diff]");
    Console.Error.WriteLine("       DependencyIntelligence.Benchmark compare <NuGet package or Maven group:artifact> <from> <to>");
    return 2;
}

var rows = BreakingChangeBenchmark.ParseJsonLines(await File.ReadAllTextAsync(args[0]));
if (rows.Count == 0)
{
    Console.Error.WriteLine("The dataset has no rows.");
    return 2;
}

var engine = new RiskEngineService(
    new KnowledgeGraphService(NullLogger<KnowledgeGraphService>.Instance),
    NullLogger<RiskEngineService>.Instance);

var result = await BreakingChangeBenchmark.RunAsync(engine, rows);

Console.WriteLine($"Dataset: {args[0]} ({rows.Count} labeled upgrades, {rows.Count(r => r.Breaking)} breaking)");
if (rows.Count < 100)
    Console.WriteLine("WARNING: fewer than 100 rows. These figures are anecdotal, not a validation.");
Console.WriteLine();
Console.WriteLine("| Scope | N | Precision | Recall | F1 | Accuracy |");
Console.WriteLine("|-------|---|-----------|--------|----|----------|");
PrintRow("all", result.Overall);
foreach (var (ecosystem, metrics) in result.ByEcosystem.OrderBy(e => e.Key))
    PrintRow(ecosystem, metrics);

Console.WriteLine();
Console.WriteLine("Trivial baselines on the same data (the predictor should clearly beat these):");
Console.WriteLine("| Baseline | N | Precision | Recall | F1 | Accuracy |");
Console.WriteLine("|----------|---|-----------|--------|----|----------|");
foreach (var (name, metrics) in result.Baselines)
    PrintRow(name, metrics);

if (args.Contains("--api-diff"))
{
    var api = await BreakingChangeBenchmark.RunApiSurfaceAsync(CreateComparer(), engine, rows);

    Console.WriteLine();
    Console.WriteLine($"Public API comparison: {api.Covered} of {api.Rows} rows could be compared (NuGet and Maven packages only); all figures below use just those rows.");
    if (api.Covered == 0)
    {
        Console.WriteLine("No rows were covered, so there is nothing to report.");
    }
    else
    {
        if (api.Covered < 100)
            Console.WriteLine("WARNING: fewer than 100 covered rows. These figures are anecdotal, not a validation.");
        Console.WriteLine("| Predictor | N | Precision | Recall | F1 | Accuracy |");
        Console.WriteLine("|-----------|---|-----------|--------|----|----------|");
        PrintRow("version heuristic (major bump)", api.VersionHeuristic);
        PrintRow("public API removed or changed", api.ApiSurface);
        PrintRow("either signal", api.Combined);
    }
}

if (args.Contains("--misses"))
{
    Console.WriteLine();
    Console.WriteLine("False positives (predicted breaking, was not):");
    foreach (var row in result.FalsePositives) Console.WriteLine($"  {Describe(row)}");
    Console.WriteLine("False negatives (missed a breaking change):");
    foreach (var row in result.FalseNegatives) Console.WriteLine($"  {Describe(row)}");
}

return 0;

static IApiSurfaceComparer CreateComparer()
{
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    return new CompositeApiSurfaceComparer(
        new NuGetApiSurfaceComparer(http, NullLogger<NuGetApiSurfaceComparer>.Instance),
        new MavenApiSurfaceComparer(http, NullLogger<MavenApiSurfaceComparer>.Instance));
}

static void PrintRow(string scope, ClassificationMetrics m) =>
    Console.WriteLine($"| {scope} | {m.Total} | {m.Precision:P1} | {m.Recall:P1} | {m.F1:P1} | {m.Accuracy:P1} |");

static string Describe(LabeledUpgrade row) =>
    $"{row.Ecosystem}/{row.Package} {row.From} -> {row.To}" + (row.Source is null ? "" : $"  ({row.Source})");
