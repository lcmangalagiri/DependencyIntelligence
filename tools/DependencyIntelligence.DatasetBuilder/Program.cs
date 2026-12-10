using System.Text.Json;
using DependencyIntelligence.DatasetBuilder;

// Usage: dotnet run --project tools/DependencyIntelligence.DatasetBuilder -- \
//          --repos owner/repo [owner/repo ...] --out dataset.jsonl [--token <t>] [--max-rows 200] [--max-prs 300]
//
// Mines labeled upgrades from the Dependabot and Renovate pull requests of the given repositories and writes one JSON
// object per line, in the format tools/DependencyIntelligence.Benchmark reads. See benchmarks/README.md for what the
// labels mean and where they are unreliable.

var repos = new List<string>();
var index = Array.IndexOf(args, "--repos");
if (index >= 0)
{
    for (var i = index + 1; i < args.Length && !args[i].StartsWith("--"); i++)
        repos.Add(args[i]);
}

var outPath = GetOption("--out");
var token = GetOption("--token") ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN");
var maxRows = int.TryParse(GetOption("--max-rows"), out var r) ? r : 200;
var maxPrs = int.TryParse(GetOption("--max-prs"), out var p) ? p : 300;

if (repos.Count == 0 || outPath is null)
{
    Console.Error.WriteLine("Usage: DatasetBuilder --repos owner/repo [owner/repo ...] --out dataset.jsonl [--token t] [--max-rows 200] [--max-prs 300]");
    return 2;
}

if (string.IsNullOrEmpty(token))
    Console.Error.WriteLine("No token: GitHub allows only 60 unauthenticated requests per hour, enough for a handful of rows.");

var collector = new DatasetCollector(new HttpClient(), token);
var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var written = 0;

await using var writer = new StreamWriter(outPath, append: true);
foreach (var repo in repos)
{
    Console.WriteLine($"== {repo}");
    try
    {
        var rows = await collector.CollectAsync(repo, maxRows, maxPrs, DatasetCollector.DefaultIgnoredChecks, Console.WriteLine);
        foreach (var row in rows)
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(row, options));
            written++;
        }
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        break;
    }
}

Console.WriteLine($"Wrote {written} rows to {outPath}");
return written > 0 ? 0 : 1;

string? GetOption(string name)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}
