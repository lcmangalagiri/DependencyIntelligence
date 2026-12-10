using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DependencyIntelligence.DatasetBuilder;

/// <summary>
/// One package upgrade mined from a bot pull request.
/// </summary>
public sealed record BotUpgrade(string Ecosystem, string Package, string From, string To);

/// <summary>
/// One labeled row for the breaking-change benchmark.
/// </summary>
public sealed record DatasetRow(
    string Ecosystem, string Package, string From, string To, bool Breaking, string Source, string CiConclusion, int ChecksConsidered,
    string Bot = "dependabot");

/// <summary>
/// Reads the upgrade out of a Renovate pull request. Renovate's title names the package and target
/// ("Update dependency lodash to v4.17.21") but not the old version, which is in the change table of the PR body
/// ("`4.17.20` -> `4.17.21`"), and its branch name does not say which ecosystem it is, so the changed files decide.
/// Grouped updates ("Update all non-major dependencies") name no single package and are skipped.
/// </summary>
public static partial class RenovatePullRequest
{
    [GeneratedRegex(@"[Uu]pdate\s+(?:dependency\s+)?(?<name>[^\s]+)\s+to\s+v?(?<to>[^\s]+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex UpdateTitle();

    [GeneratedRegex(@"`(?<from>[^`\s]+)`\s*(?:->|→)\s*`(?<to>[^`\s]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex ChangeCell();

    public static (string Name, string To)? ParseTitle(string title)
    {
        var match = UpdateTitle().Match(title.Trim());
        if (!match.Success) return null;

        var name = match.Groups["name"].Value;
        // "update dependency" always names one package; "update all non-major dependencies" never does
        return name is "all" or "dependencies" or "docker" ? null : (name.Trim('`'), match.Groups["to"].Value.TrimEnd('.', ','));
    }

    public static BotUpgrade? Parse(string title, string? body, IReadOnlyList<string> changedFiles)
    {
        var target = ParseTitle(title);
        if (target is null || string.IsNullOrWhiteSpace(body)) return null;

        var change = ChangeCell().Match(body);
        if (!change.Success) return null;

        var ecosystem = EcosystemOf(changedFiles);
        if (ecosystem is null) return null;

        return new BotUpgrade(ecosystem, target.Value.Name, Clean(change.Groups["from"].Value), Clean(change.Groups["to"].Value));
    }

    /// <summary>
    /// First recognizable manifest or lockfile wins. Files from several ecosystems in one PR are ambiguous, so
    /// anything with more than one ecosystem is skipped.
    /// </summary>
    public static string? EcosystemOf(IEnumerable<string> files)
    {
        var found = files.Select(f => Path.GetFileName(f).ToLowerInvariant())
            .Select(f => f switch
            {
                "package.json" or "package-lock.json" or "yarn.lock" or "pnpm-lock.yaml" => "npm",
                "directory.packages.props" or "packages.config" or "packages.lock.json" => "NuGet",
                "requirements.txt" or "poetry.lock" or "pipfile.lock" or "pyproject.toml" => "pip",
                "cargo.toml" or "cargo.lock" => "Cargo",
                "pom.xml" => "Maven",
                "go.mod" or "go.sum" => "Go",
                _ when f.EndsWith(".csproj") || f.EndsWith(".fsproj") || f.EndsWith(".vbproj") => "NuGet",
                _ => null
            })
            .Where(e => e is not null)
            .Distinct()
            .ToList();

        return found.Count == 1 ? found[0] : null;
    }

    private static string Clean(string version) => version.Trim().TrimEnd('.', ',', ';').TrimStart('v', 'V', '^', '~', '=');
}

/// <summary>
/// Reads the upgrade out of a Dependabot pull request: the title gives the package and versions
/// ("Bump x from 1.2.3 to 1.3.0") and the branch name ("dependabot/npm_and_yarn/x-1.3.0") gives the ecosystem.
/// Grouped updates and ecosystems we cannot label (GitHub Actions, Docker) are skipped.
/// </summary>
public static partial class DependabotPullRequest
{
    private static readonly Dictionary<string, string> Ecosystems = new(StringComparer.OrdinalIgnoreCase)
    {
        ["npm_and_yarn"] = "npm",
        ["nuget"] = "NuGet",
        ["pip"] = "pip",
        ["cargo"] = "Cargo",
        ["maven"] = "Maven"
    };

    [GeneratedRegex(@"\b[Bb]ump\s+(?<name>\S+)\s+from\s+(?<from>\S+)\s+to\s+(?<to>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex BumpTitle();

    public static BotUpgrade? Parse(string title, string headBranch)
    {
        // dependabot/<ecosystem>/<rest>
        var parts = headBranch.Split('/');
        if (parts.Length < 3 || !string.Equals(parts[0], "dependabot", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Ecosystems.TryGetValue(parts[1], out var ecosystem)) return null;

        var match = BumpTitle().Match(title);
        if (!match.Success) return null; // grouped updates ("Bump the x group ...") have no single upgrade

        return new BotUpgrade(ecosystem, match.Groups["name"].Value, Clean(match.Groups["from"].Value), Clean(match.Groups["to"].Value));
    }

    private static string Clean(string version) => version.Trim().TrimEnd('.', ',', ';').TrimStart('v', 'V');
}

/// <summary>
/// Labels an upgrade by what CI said about the bot's own commit.
/// Breaking = at least one check failed. Not breaking = at least one check ran and all passed.
/// No usable signal = no row. This is a proxy: a failing check can be flaky or unrelated to the upgrade,
/// which is why the rows keep the evidence (source URL, conclusion, number of checks) for auditing.
/// </summary>
public static class CiLabel
{
    private static readonly string[] Failing = ["failure", "timed_out", "action_required", "startup_failure"];
    private static readonly string[] Passing = ["success", "neutral", "skipped"];

    public static (bool? Breaking, string Conclusion, int Considered) FromCheckRuns(IEnumerable<(string Name, string? Status, string? Conclusion)> checks, IReadOnlyList<string> ignoredNameParts)
    {
        var considered = checks
            .Where(c => string.Equals(c.Status, "completed", StringComparison.OrdinalIgnoreCase))
            .Where(c => !ignoredNameParts.Any(p => c.Name.Contains(p, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (considered.Count == 0) return (null, "no-signal", 0);
        if (considered.Any(c => Failing.Contains(c.Conclusion ?? "", StringComparer.OrdinalIgnoreCase))) return (true, "failure", considered.Count);
        if (considered.All(c => Passing.Contains(c.Conclusion ?? "", StringComparer.OrdinalIgnoreCase))) return (false, "success", considered.Count);

        return (null, "inconclusive", considered.Count); // cancelled or still running
    }
}

/// <summary>
/// Mines labeled upgrades from the Dependabot and Renovate pull requests of public (or accessible) repositories.
/// </summary>
public sealed class DatasetCollector
{
    public static readonly IReadOnlyList<string> DefaultIgnoredChecks = ["codeql", "dependabot", "license", "label", "stale", "cla"];

    private readonly HttpClient _http;

    public DatasetCollector(HttpClient http, string? token)
    {
        _http = http;
        _http.BaseAddress ??= new Uri("https://api.github.com/");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence-DatasetBuilder/1.0");
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrEmpty(token))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <param name="maxRows">Stop after this many labeled rows.</param>
    /// <param name="maxPullRequestsScanned">Upper bound on pull requests examined, to bound API usage.</param>
    public async Task<IReadOnlyList<DatasetRow>> CollectAsync(
        string repository, int maxRows, int maxPullRequestsScanned, IReadOnlyList<string> ignoredChecks, Action<string>? log = null)
    {
        var rows = new List<DatasetRow>();
        var scanned = 0;

        for (var page = 1; rows.Count < maxRows && scanned < maxPullRequestsScanned; page++)
        {
            using var pulls = await GetJsonAsync($"repos/{repository}/pulls?state=closed&sort=created&direction=desc&per_page=50&page={page}");
            if (pulls is null || pulls.RootElement.GetArrayLength() == 0) break;

            foreach (var pull in pulls.RootElement.EnumerateArray())
            {
                if (rows.Count >= maxRows || scanned >= maxPullRequestsScanned) break;

                var author = pull.GetProperty("user").GetProperty("login").GetString();
                var isDependabot = string.Equals(author, "dependabot[bot]", StringComparison.OrdinalIgnoreCase);
                var isRenovate = string.Equals(author, "renovate[bot]", StringComparison.OrdinalIgnoreCase);
                if (!isDependabot && !isRenovate) continue;
                scanned++;

                var number = pull.GetProperty("number").GetInt32();
                var title = pull.GetProperty("title").GetString() ?? "";

                BotUpgrade? upgrade;
                if (isDependabot)
                {
                    upgrade = DependabotPullRequest.Parse(title, pull.GetProperty("head").GetProperty("ref").GetString() ?? "");
                }
                else
                {
                    // Renovate's title has no "from" version and its branch no ecosystem: read the body and the changed files
                    var body = pull.TryGetProperty("body", out var bodyElement) && bodyElement.ValueKind == JsonValueKind.String ? bodyElement.GetString() : null;
                    var titleMatch = RenovatePullRequest.ParseTitle(title);
                    upgrade = titleMatch is null ? null : RenovatePullRequest.Parse(title, body, await ChangedFilesAsync(repository, number));
                }

                if (upgrade is null) continue;

                var url = pull.GetProperty("html_url").GetString() ?? "";

                var botCommit = await FirstCommitShaAsync(repository, number);
                if (botCommit is null) continue;

                var checks = await CheckRunsAsync(repository, botCommit);
                var (breaking, conclusion, considered) = CiLabel.FromCheckRuns(checks, ignoredChecks);
                if (breaking is null)
                {
                    log?.Invoke($"skip {url}: {conclusion}");
                    continue;
                }

                rows.Add(new DatasetRow(upgrade.Ecosystem, upgrade.Package, upgrade.From, upgrade.To, breaking.Value, url, conclusion, considered,
                    Bot: isRenovate ? "renovate" : "dependabot"));
                log?.Invoke($"row  {upgrade.Ecosystem}/{upgrade.Package} {upgrade.From}->{upgrade.To} breaking={breaking.Value}");
            }
        }

        return rows;
    }

    private async Task<List<string>> ChangedFilesAsync(string repository, int pullNumber)
    {
        var names = new List<string>();
        using var files = await GetJsonAsync($"repos/{repository}/pulls/{pullNumber}/files?per_page=100");
        if (files is null) return names;

        foreach (var file in files.RootElement.EnumerateArray())
        {
            if (file.TryGetProperty("filename", out var name) && name.GetString() is { } value)
                names.Add(value);
        }

        return names;
    }

    private async Task<string?> FirstCommitShaAsync(string repository, int pullNumber)
    {
        // The first commit is the bot's own. Later commits may be a human fixing the break, which must not hide it.
        using var commits = await GetJsonAsync($"repos/{repository}/pulls/{pullNumber}/commits?per_page=1");
        if (commits is null || commits.RootElement.GetArrayLength() == 0) return null;

        return commits.RootElement[0].GetProperty("sha").GetString();
    }

    private async Task<List<(string Name, string? Status, string? Conclusion)>> CheckRunsAsync(string repository, string sha)
    {
        var result = new List<(string, string?, string?)>();
        using var document = await GetJsonAsync($"repos/{repository}/commits/{sha}/check-runs?per_page=100");
        if (document is null || !document.RootElement.TryGetProperty("check_runs", out var runs)) return result;

        foreach (var run in runs.EnumerateArray())
        {
            result.Add((
                run.GetProperty("name").GetString() ?? "",
                run.TryGetProperty("status", out var status) ? status.GetString() : null,
                run.TryGetProperty("conclusion", out var conclusion) && conclusion.ValueKind == JsonValueKind.String ? conclusion.GetString() : null));
        }

        return result;
    }

    private async Task<JsonDocument?> GetJsonAsync(string relativeUrl)
    {
        using var response = await _http.GetAsync(relativeUrl);

        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden || response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException(
                $"GitHub refused the request ({(int)response.StatusCode}); this is usually the rate limit. Pass a token with --token or GITHUB_TOKEN.");

        if (!response.IsSuccessStatusCode) return null;

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
