using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DependencyIntelligence.Core;
using DependencyIntelligence.Core.Models;
using Microsoft.Extensions.Logging;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// Posts the analysis as an Azure DevOps pull request thread and status through the REST API.
/// Also holds the Markdown rendering shared with <see cref="GitHubPrReporter"/>, and the report types.
/// </summary>
public sealed class PrCommentReporter
{
    private readonly HttpClient _http;
    private readonly ILogger<PrCommentReporter> _logger;

    public PrCommentReporter(HttpClient http, ILogger<PrCommentReporter> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>
    /// Configure the reporter for Azure DevOps PR commenting.
    /// Uses SYSTEM_ACCESSTOKEN from the pipeline environment.
    /// </summary>
    public void Configure(string orgUrl, string project, string repoId, int pullRequestId, string accessToken)
    {
        _http.BaseAddress = new Uri($"{orgUrl.TrimEnd('/')}/{project}/_apis/git/repositories/{repoId}/pullRequests/{pullRequestId}/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    /// <summary>
    /// Post a full dependency analysis report as a PR thread comment.
    /// </summary>
    public async Task<bool> PostAnalysisReportAsync(PrAnalysisReport report)
    {
        var markdown = RenderMarkdown(report);
        var status = report.OverallRisk >= RiskLevel.High ? "closed" : "active";

        var thread = new
        {
            comments = new[]
            {
                new { parentCommentId = 0, content = markdown, commentType = 1 }
            },
            status,
            properties = new
            {
                MicrosoftTeamFoundationDiscussionSupportsMarkdown = new { type = "System.Int32", value = 1 }
            }
        };

        var json = JsonSerializer.Serialize(thread);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _http.PostAsync("threads?api-version=7.1", content);

        if (response.IsSuccessStatusCode)
        {
            _logger.LogInformation("Posted PR comment: {RiskLevel} risk, {ChangeCount} changes", report.OverallRisk, report.Changes.Count);
            return true;
        }

        _logger.LogError("Failed to post PR comment: {Status} - {Body}",
            response.StatusCode, await response.Content.ReadAsStringAsync());
        return false;
    }

    /// <summary>
    /// Update the PR status (build policy) indicating dependency analysis result.
    /// </summary>
    public async Task<bool> PostStatusAsync(PrAnalysisReport report, string statusContext = "dependency-intelligence")
    {
        // Post to the PR statuses endpoint
        var state = report.OverallRisk switch
        {
            RiskLevel.Critical => "failed",
            RiskLevel.High => "failed",
            _ => "succeeded"
        };

        var status = new
        {
            state,
            description = $"Dependency risk: {report.OverallRisk} ({report.Changes.Count} changes analyzed)",
            context = new { name = statusContext, genre = "dependency-intelligence" }
        };

        // Use the iterations status API
        var baseUrl = _http.BaseAddress!.ToString().Replace("pullRequests/", "");
        var json = JsonSerializer.Serialize(status);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _http.PostAsync($"statuses?api-version=7.1", content);

        if (response.IsSuccessStatusCode)
        {
            _logger.LogInformation("Posted PR status: {State}", state);
            return true;
        }

        _logger.LogWarning("Failed to post PR status: {Status}", response.StatusCode);
        return false;
    }

    /// <summary>
    /// Markdown body shared by every reporter (Azure DevOps thread, GitHub comment, job summary).
    /// </summary>
    /// <param name="maxTableRows">
    /// Rows shown in the changes table, highest risk first. Lockfile updates can touch hundreds of packages and
    /// GitHub rejects comments over 65,536 characters, so the comment lists the risky ones and counts the rest.
    /// </param>
    public static string RenderMarkdown(PrAnalysisReport report, int maxTableRows = 40)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 🧠 Dependency Intelligence Analysis");
        sb.AppendLine();

        // Summary
        var riskEmoji = report.OverallRisk switch
        {
            RiskLevel.Critical => "🔴",
            RiskLevel.High => "🟠",
            RiskLevel.Medium => "🟡",
            _ => "🟢"
        };
        sb.AppendLine($"**Overall Risk:** {riskEmoji} **{report.OverallRisk}**");
        if (report.MergeSignal != MergeSignal.None)
        {
            var signalText = report.MergeSignal switch
            {
                MergeSignal.LowRisk => "🟢 low-risk (within policy; still your call)",
                MergeSignal.Blocked => "⛔ blocked",
                _ => "👀 needs review"
            };
            sb.AppendLine($"**Merge signal:** {signalText}");
            foreach (var reason in report.MergeReasons)
                sb.AppendLine($"  - {reason}");
            if (report.MergeReasons.Count > 0) sb.AppendLine();
        }
        sb.AppendLine($"**Changes Detected:** {report.Changes.Count} dependency modification(s)");
        sb.AppendLine();

        if (report.Warnings.Count > 0)
        {
            sb.AppendLine("### ⚠️ Not analyzed");
            sb.AppendLine();
            foreach (var warning in report.Warnings)
                sb.AppendLine($"- {warning}");
            sb.AppendLine();
        }

        // Changes table
        if (report.Changes.Count > 0)
        {
            sb.AppendLine("### 📦 Dependency Changes");
            sb.AppendLine();
            sb.AppendLine("| Package | Change | Version | Risk |");
            sb.AppendLine("|---------|--------|---------|------|");

            var ordered = report.Changes
                .OrderByDescending(c => c.Risk?.Level ?? RiskLevel.Low)
                .ThenByDescending(c => c.Risk?.AdvisoryIds.Count ?? 0)
                .ThenBy(c => c.Change.IsTransitive == true ? 1 : 0)
                .ToList();

            foreach (var change in ordered.Take(maxTableRows))
            {
                var changeIcon = change.Change.ChangeType switch
                {
                    ChangeType.Added => "➕ Added",
                    ChangeType.Removed => "➖ Removed",
                    ChangeType.Upgraded => "⬆️ Upgraded",
                    ChangeType.Downgraded => "⬇️ Downgraded",
                    _ => "🔄 Changed"
                };

                var versionStr = change.Change.ChangeType == ChangeType.Upgraded
                    ? $"{change.Change.OldVersion} → {change.Change.NewVersion}"
                    : change.Change.NewVersion ?? change.Change.OldVersion ?? "-";

                var riskStr = change.Risk?.Level switch
                {
                    RiskLevel.Critical => "🔴 Critical",
                    RiskLevel.High => "🟠 High",
                    RiskLevel.Medium => "🟡 Medium",
                    RiskLevel.Low => "🟢 Low",
                    _ => "⚪ N/A"
                };

                var link = PackageLinks.For(change.Change.Ecosystem, change.Change.PackageName,
                    change.Change.NewVersion ?? change.Change.OldVersion);
                var packageCell = link is null
                    ? $"`{change.Change.PackageName}`"
                    : $"[`{change.Change.PackageName}`]({link})";

                var changeLabel = change.Change.IsTransitive == true ? $"{changeIcon} (transitive)" : changeIcon;
                sb.AppendLine($"| {packageCell} | {changeLabel} | {versionStr} | {riskStr} |");
            }

            if (ordered.Count > maxTableRows)
            {
                var hidden = ordered.Skip(maxTableRows).ToList();
                sb.AppendLine();
                sb.AppendLine($"*{hidden.Count} more change(s) not shown, all rated {hidden.Max(c => c.Risk?.Level ?? RiskLevel.Low)} or lower. The job summary and JSON output list everything.*");
            }
            sb.AppendLine();

            // Concrete fixes for advisories, so the finding is actionable
            var fixes = report.Changes
                .Where(c => c.Risk?.AdvisoryIds.Count > 0)
                .Take(25)
                .ToList();
            if (fixes.Count > 0)
            {
                sb.AppendLine("### 🔧 Security fixes");
                sb.AppendLine();
                foreach (var change in fixes)
                {
                    var risk = change.Risk!;
                    var ids = string.Join(", ", risk.AdvisoryIds.Take(3)) + (risk.AdvisoryIds.Count > 3 ? $" +{risk.AdvisoryIds.Count - 3} more" : "");
                    sb.AppendLine(risk.SuggestedMinimumVersion is { } fix
                        ? $"- `{change.Change.PackageName}` {change.Change.NewVersion}: {ids}. **Upgrade to {fix} or later.**"
                        : $"- `{change.Change.PackageName}` {change.Change.NewVersion}: {ids}. No fixed version is named in the advisory data.");
                }
                sb.AppendLine();
            }
        }

        // Impact
        if (report.AffectedTeams.Count > 0)
        {
            sb.AppendLine("### 🎯 Impact");
            sb.AppendLine();
            sb.AppendLine($"- **Affected Teams:** {string.Join(", ", report.AffectedTeams)}");
            sb.AppendLine($"- **Affected Repos:** {report.AffectedRepoCount}");
            sb.AppendLine();
        }

        // Risk factors
        if (report.RiskFactors.Count > 0)
        {
            sb.AppendLine("### ⚠️ Risk Factors");
            sb.AppendLine();
            foreach (var factor in report.RiskFactors.Take(maxTableRows))
                sb.AppendLine($"- {factor}");
            if (report.RiskFactors.Count > maxTableRows)
                sb.AppendLine($"- *…and {report.RiskFactors.Count - maxTableRows} more*");
            sb.AppendLine();
        }

        // Recommendations
        if (report.Recommendations.Count > 0)
        {
            sb.AppendLine("### 💡 Recommendations");
            sb.AppendLine();
            foreach (var rec in report.Recommendations)
                sb.AppendLine($"- {rec}");
            sb.AppendLine();
        }

        // Rollout suggestion
        if (report.SuggestedRolloutStrategy is not null)
        {
            sb.AppendLine($"### 🚀 Suggested Rollout: **{report.SuggestedRolloutStrategy}**");
            sb.AppendLine();
        }

        // GitHub rejects comments over 65,536 characters; cut the body, never the footer
        const int bodyLimit = 60000;
        if (sb.Length > bodyLimit)
        {
            sb.Length = bodyLimit;
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("*…report truncated to fit the comment size limit. The job summary has the full report.*");
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine($"*Generated by Dependency Intelligence PR Agent. {Disclaimer.Short}*");

        return sb.ToString();
    }
}

/// <summary>
/// Full analysis report for a PR.
/// </summary>
public sealed class PrAnalysisReport
{
    public RiskLevel OverallRisk { get; set; }
    public List<AnalyzedChange> Changes { get; init; } = [];
    public List<string> AffectedTeams { get; init; } = [];
    public int AffectedRepoCount { get; set; }
    public double BlastRadius { get; set; }
    public List<string> RiskFactors { get; init; } = [];
    public List<string> Recommendations { get; init; } = [];
    public RolloutStrategy? SuggestedRolloutStrategy { get; set; }
    public bool ShouldBlock { get; set; }
    public MergeSignal MergeSignal { get; set; }
    public List<string> MergeReasons { get; init; } = [];

    /// <summary>
    /// Files or checks that could not be analyzed, shown in the comment so a gap is never silent.
    /// </summary>
    public List<string> Warnings { get; init; } = [];
}

public sealed class AnalyzedChange
{
    public required DependencyChange Change { get; init; }
    public RiskScore? Risk { get; init; }
    public ImpactAnalysis? Impact { get; init; }
}
