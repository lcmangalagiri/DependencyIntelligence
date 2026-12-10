using System.Text.Json;
using System.Text.Json.Serialization;
using DependencyIntelligence.Core.Models;
using DependencyIntelligence.RiskEngine;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// Outcome the agent recommends for automation. It is a signal to feed your own rules (auto-merge,
/// required reviews), not a guarantee that a change is safe.
/// </summary>
public enum MergeSignal
{
    /// <summary>No dependency changes were found.</summary>
    None,

    /// <summary>Every change is within the configured risk limit and nothing needs a human look.</summary>
    LowRisk,

    /// <summary>At least one change needs a person to review it.</summary>
    NeedsReview,

    /// <summary>Critical risk: the change should not merge without explicit approval.</summary>
    Blocked
}

public static class MergeSignalExtensions
{
    /// <summary>
    /// Stable kebab-case value used for workflow outputs and pipeline variables.
    /// </summary>
    public static string ToOutputValue(this MergeSignal signal) => signal switch
    {
        MergeSignal.LowRisk => "low-risk",
        MergeSignal.NeedsReview => "needs-review",
        MergeSignal.Blocked => "blocked",
        _ => "none"
    };
}

/// <summary>
/// Team policy for how reports turn into automation signals.
/// </summary>
public sealed class PrPolicy
{
    /// <summary>
    /// Highest overall risk that can still produce a <see cref="MergeSignal.LowRisk"/> signal.
    /// </summary>
    public RiskLevel AutoMergeMaxRisk { get; set; } = RiskLevel.Low;

    /// <summary>
    /// Whether to add a "dependency-risk: ..." label to the pull request (GitHub only).
    /// </summary>
    public bool ApplyLabels { get; set; } = true;

    /// <summary>
    /// Whether to post the report as a pull request comment (GitHub) or thread and status (Azure DevOps).
    /// The job summary, workflow outputs and pipeline variables are always produced.
    /// </summary>
    public bool PostComment { get; set; } = true;

    /// <summary>
    /// Compare the public API of NuGet upgrades by downloading both package versions from nuget.org.
    /// </summary>
    public bool ApiDiffEnabled { get; set; } = true;

    /// <summary>
    /// Most package pairs compared per run; the rest use version-based signals only.
    /// </summary>
    public int ApiDiffMaxPackages { get; set; } = 25;
}

/// <summary>
/// Contents of an optional .dependency-intelligence.json in the repository root:
/// <code>
/// {
///   "riskEngine": { "securityWeight": 0.4, "blastRadiusWeight": 0.1 },
///   "autoMerge": { "maxRisk": "Low" },
///   "labels": { "apply": true }
/// }
/// </code>
/// </summary>
public sealed class PolicyFile
{
    public const string DefaultFileName = ".dependency-intelligence.json";

    public RiskEngineOptions RiskEngine { get; set; } = new();
    public AutoMergeSection AutoMerge { get; set; } = new();
    public LabelsSection Labels { get; set; } = new();
    public ApiDiffSection ApiDiff { get; set; } = new();

    public sealed class AutoMergeSection
    {
        public RiskLevel MaxRisk { get; set; } = RiskLevel.Low;
    }

    public sealed class LabelsSection
    {
        public bool Apply { get; set; } = true;
    }

    public sealed class ApiDiffSection
    {
        public bool Enabled { get; set; } = true;
        public int MaxPackages { get; set; } = 25;
    }

    public PrPolicy ToPolicy() => new()
    {
        AutoMergeMaxRisk = AutoMerge.MaxRisk,
        ApplyLabels = Labels.Apply,
        ApiDiffEnabled = ApiDiff.Enabled,
        ApiDiffMaxPackages = Math.Max(0, ApiDiff.MaxPackages)
    };

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Loads the policy at <paramref name="path"/>, or the defaults when the file does not exist.
    /// Throws <see cref="FormatException"/> with the file name for malformed JSON so the user sees what to fix.
    /// </summary>
    public static PolicyFile Load(string path)
    {
        if (!File.Exists(path))
            return new PolicyFile();

        try
        {
            return JsonSerializer.Deserialize<PolicyFile>(File.ReadAllText(path), Options) ?? new PolicyFile();
        }
        catch (JsonException ex)
        {
            throw new FormatException($"{path} is not valid: {ex.Message}", ex);
        }
    }
}

/// <summary>
/// Links to the package's release page on its registry, so reviewers can read release notes in one click.
/// </summary>
public static class PackageLinks
{
    /// <summary>
    /// Null for ecosystems without a predictable page (for example Maven, which needs group IDs).
    /// </summary>
    public static string? For(string ecosystem, string name, string? version)
    {
        var escapedName = Uri.EscapeDataString(name);

        // A range or wildcard ("11.*", ">=1.0 <2.0", "1.x") names no single release page, so link to the package itself
        var isSpecificVersion = version is not null && version.IndexOfAny(['*', '<', '>', ',', ' ', '|', '[', '(']) < 0
            && !version.Split('.').Any(part => part.Equals("x", StringComparison.OrdinalIgnoreCase));
        var escapedVersion = isSpecificVersion ? Uri.EscapeDataString(version!.TrimStart('^', '~', '=', 'v', 'V')) : null;

        return ecosystem.ToLowerInvariant() switch
        {
            "nuget" or "nuget-native" => escapedVersion is null
                ? $"https://www.nuget.org/packages/{escapedName}"
                : $"https://www.nuget.org/packages/{escapedName}/{escapedVersion}",
            "npm" => name.StartsWith('@')
                ? $"https://www.npmjs.com/package/{name}"
                : escapedVersion is null
                    ? $"https://www.npmjs.com/package/{escapedName}"
                    : $"https://www.npmjs.com/package/{escapedName}/v/{escapedVersion}",
            "pip" => escapedVersion is null
                ? $"https://pypi.org/project/{escapedName}/"
                : $"https://pypi.org/project/{escapedName}/{escapedVersion}/",
            "cargo" => escapedVersion is null
                ? $"https://crates.io/crates/{escapedName}"
                : $"https://crates.io/crates/{escapedName}/{escapedVersion}",
            "go" => !isSpecificVersion
                ? $"https://pkg.go.dev/{name}"
                : $"https://pkg.go.dev/{name}@{(version!.StartsWith('v') ? version : "v" + version)}",
            "maven" when name.Contains(':') => version is null
                ? $"https://central.sonatype.com/artifact/{name.Replace(':', '/')}"
                : $"https://central.sonatype.com/artifact/{name.Replace(':', '/')}/{escapedVersion}",
            _ => null
        };
    }
}
