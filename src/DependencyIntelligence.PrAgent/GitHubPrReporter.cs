using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// Reports analysis results on GitHub: a sticky pull request comment (updated in place on every push),
/// the job summary, workflow outputs and error annotations.
/// </summary>
public sealed class GitHubPrReporter
{
    /// <summary>
    /// Hidden marker used to find this agent's previous comment so it can be updated instead of duplicated.
    /// </summary>
    public const string CommentMarker = "<!-- dependency-intelligence-report -->";

    private readonly HttpClient _http;
    private readonly ILogger<GitHubPrReporter> _logger;
    private string _repository = "";
    private int _pullRequestNumber;

    public GitHubPrReporter(HttpClient http, ILogger<GitHubPrReporter> logger)
    {
        _http = http;
        _logger = logger;
    }

    public void Configure(string apiUrl, string repository, int pullRequestNumber, string token)
    {
        _http.BaseAddress = new Uri(apiUrl.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DependencyIntelligence-PrAgent/1.0");
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        _repository = repository;
        _pullRequestNumber = pullRequestNumber;
    }

    /// <summary>
    /// Creates the report comment, or updates the existing one. Returns false (without throwing) when the
    /// token lacks permission, which is normal for pull requests from forks.
    /// </summary>
    public async Task<bool> PostAnalysisReportAsync(PrAnalysisReport report)
    {
        var body = CommentMarker + "\n" + PrCommentReporter.RenderMarkdown(report);

        try
        {
            var existingId = await FindExistingCommentIdAsync();

            var payload = new StringContent(JsonSerializer.Serialize(new { body }), Encoding.UTF8, "application/json");
            var response = existingId is { } id
                ? await _http.PatchAsync($"repos/{_repository}/issues/comments/{id}", payload)
                : await _http.PostAsync($"repos/{_repository}/issues/{_pullRequestNumber}/comments", payload);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("{Action} PR comment: {Risk} risk, {Count} changes",
                    existingId is null ? "Posted" : "Updated", report.OverallRisk, report.Changes.Count);
                return true;
            }

            _logger.LogWarning(
                "Could not post PR comment ({Status}). Fork pull requests get a read-only token; the job summary still has the report.",
                response.StatusCode);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Could not reach the GitHub API to post the PR comment");
            return false;
        }
    }

    /// <summary>
    /// Prefix of the labels this agent manages. Only labels with this prefix are ever removed.
    /// </summary>
    public const string LabelPrefix = "dependency-risk: ";

    /// <summary>
    /// Sets one "dependency-risk: low|medium|high|critical" label on the pull request, replacing any earlier
    /// label from this agent, so maintainers can filter, require reviews or auto-merge by label. GitHub creates the
    /// label on first use. Returns false (without throwing) when the token cannot edit labels, e.g. on fork PRs.
    /// </summary>
    public async Task<bool> ApplyRiskLabelAsync(PrAnalysisReport report)
    {
        if (report.Changes.Count == 0) return true;

        var wanted = LabelPrefix + report.OverallRisk.ToString().ToLowerInvariant();
        var labelsUrl = $"repos/{_repository}/issues/{_pullRequestNumber}/labels";

        try
        {
            var current = await _http.GetAsync(labelsUrl + "?per_page=100");
            if (current.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await current.Content.ReadAsStringAsync());
                foreach (var label in document.RootElement.EnumerateArray())
                {
                    var name = label.GetProperty("name").GetString();
                    if (name is not null && name.StartsWith(LabelPrefix, StringComparison.Ordinal) && name != wanted)
                        await _http.DeleteAsync($"{labelsUrl}/{Uri.EscapeDataString(name)}");
                }
            }

            var payload = new StringContent(JsonSerializer.Serialize(new { labels = new[] { wanted } }), Encoding.UTF8, "application/json");
            var response = await _http.PostAsync(labelsUrl, payload);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Applied label '{Label}'", wanted);
                return true;
            }

            _logger.LogWarning("Could not apply label ({Status}); the token may lack permission (fork PR?)", response.StatusCode);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Could not reach the GitHub API to apply the risk label");
            return false;
        }
    }

    private async Task<long?> FindExistingCommentIdAsync()
    {
        // Only the first 100 comments are checked; a missed marker just results in a new comment
        var response = await _http.GetAsync($"repos/{_repository}/issues/{_pullRequestNumber}/comments?per_page=100");
        if (!response.IsSuccessStatusCode) return null;

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var comment in document.RootElement.EnumerateArray())
        {
            var text = comment.TryGetProperty("body", out var bodyElement) ? bodyElement.GetString() : null;
            if (text is not null && text.Contains(CommentMarker, StringComparison.Ordinal))
                return comment.GetProperty("id").GetInt64();
        }

        return null;
    }

    /// <summary>
    /// Writes the report to the job summary and exposes results as step outputs.
    /// Both files are provided by the Actions runner; they are skipped when running elsewhere.
    /// </summary>
    public static void WriteWorkflowOutputs(PrAnalysisReport report)
    {
        var summaryPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrEmpty(summaryPath))
            File.AppendAllText(summaryPath, PrCommentReporter.RenderMarkdown(report, maxTableRows: 1000) + "\n");

        var outputPath = Environment.GetEnvironmentVariable("GITHUB_OUTPUT");
        if (!string.IsNullOrEmpty(outputPath))
        {
            File.AppendAllText(outputPath,
                $"risk-level={report.OverallRisk}\n" +
                $"merge-signal={report.MergeSignal.ToOutputValue()}\n" +
                $"change-count={report.Changes.Count}\n" +
                $"should-block={report.ShouldBlock.ToString().ToLowerInvariant()}\n");
        }
    }

    public static void WriteAnnotation(string level, string message)
    {
        // Workflow commands are line-based; escape the characters the runner treats specially
        var escaped = message.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");
        Console.WriteLine($"::{level}::{escaped}");
    }

    /// <summary>
    /// Reads the pull request number from the event payload, falling back to GITHUB_REF (refs/pull/N/merge).
    /// </summary>
    public static int? ResolvePullRequestNumber()
    {
        var eventPath = Environment.GetEnvironmentVariable("GITHUB_EVENT_PATH");
        if (!string.IsNullOrEmpty(eventPath) && File.Exists(eventPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(eventPath));
                if (document.RootElement.TryGetProperty("pull_request", out var pr)
                    && pr.TryGetProperty("number", out var number))
                {
                    return number.GetInt32();
                }
            }
            catch (JsonException)
            {
                // Fall through to GITHUB_REF
            }
        }

        var reference = Environment.GetEnvironmentVariable("GITHUB_REF");
        var parts = reference?.Split('/');
        return parts is { Length: >= 3 } && parts[1] == "pull" && int.TryParse(parts[2], out var n) ? n : null;
    }
}
