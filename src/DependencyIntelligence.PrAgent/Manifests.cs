using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// Reads the dependencies a manifest declares by parsing the whole file (JSON, XML or the line format), instead of
/// guessing from the lines of a diff. Parsing before and after a change is what makes edits to single-line files,
/// reformatted files and multi-line elements come out right.
///
/// Supported: <c>package.json</c> (npm), <c>*.csproj/*.vbproj/*.fsproj</c>, <c>Directory.Packages.props</c>,
/// <c>Directory.Build.props</c> and <c>packages.config</c> (NuGet), <c>pom.xml</c> (Maven), <c>requirements.txt</c>
/// (pip) and <c>go.mod</c> (Go).
/// Versions that cannot be known from the file alone (MSBuild or Maven properties that are not defined in it,
/// <c>file:</c>/<c>git+</c>/<c>workspace:</c> specifiers) are skipped rather than guessed.
/// </summary>
public static partial class ManifestParser
{
    public static bool CanParse(string path)
    {
        var fileName = Path.GetFileName(path).ToLowerInvariant();
        var extension = Path.GetExtension(path).ToLowerInvariant();

        return fileName is "package.json" or "directory.packages.props" or "directory.build.props"
            or "packages.config" or "pom.xml" or "requirements.txt" or "go.mod"
            || extension is ".csproj" or ".vbproj" or ".fsproj";
    }

    /// <exception cref="FormatException">The file is malformed.</exception>
    public static IReadOnlyList<LockedPackage> Parse(string path, string content)
    {
        var fileName = Path.GetFileName(path).ToLowerInvariant();
        var extension = Path.GetExtension(path).ToLowerInvariant();

        try
        {
            return fileName switch
            {
                "package.json" => ParsePackageJson(content),
                "pom.xml" => ParsePom(content),
                "packages.config" => ParsePackagesConfig(content),
                "requirements.txt" => ParseRequirements(content),
                "go.mod" => ParseGoMod(content),
                _ when extension is ".csproj" or ".vbproj" or ".fsproj" || fileName is "directory.packages.props" or "directory.build.props"
                    => ParseMsBuild(content),
                _ => []
            };
        }
        catch (JsonException ex)
        {
            throw new FormatException($"{path} is not valid JSON: {ex.Message}", ex);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormatException($"{path} is not valid XML: {ex.Message}", ex);
        }
    }

    // ── npm ─────────────────────────────────────────────────

    [GeneratedRegex(@"^[\^~<>=v\s]*\d")]
    private static partial Regex LooksLikeVersion();

    private static List<LockedPackage> ParsePackageJson(string content)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var result = new List<LockedPackage>();

        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("package.json must contain a JSON object");

        foreach (var section in new[] { "dependencies", "devDependencies", "optionalDependencies" })
        {
            if (!document.RootElement.TryGetProperty(section, out var dependencies) || dependencies.ValueKind != JsonValueKind.Object)
                continue;

            foreach (var dependency in dependencies.EnumerateObject())
            {
                if (dependency.Value.ValueKind != JsonValueKind.String) continue;
                var spec = dependency.Value.GetString()!.Trim();

                // Skip specifiers that are not versions: workspace:*, file:../x, git+https://..., npm:alias@1, latest, *
                if (!LooksLikeVersion().IsMatch(spec)) continue;

                result.Add(new LockedPackage("npm", dependency.Name, spec, true));
            }
        }

        return result;
    }

    // ── NuGet ───────────────────────────────────────────────

    private static List<LockedPackage> ParseMsBuild(string content)
    {
        var document = XDocument.Parse(content);
        var result = new List<LockedPackage>();

        foreach (var element in document.Descendants())
        {
            var kind = element.Name.LocalName;
            if (kind is not ("PackageReference" or "PackageVersion" or "GlobalPackageReference")) continue;

            var name = (string?)element.Attribute("Include") ?? (string?)element.Attribute("Update");
            if (string.IsNullOrWhiteSpace(name)) continue;

            var version = (string?)element.Attribute("Version")
                          ?? (string?)element.Attribute("VersionOverride")
                          ?? element.Elements().FirstOrDefault(e => e.Name.LocalName == "Version")?.Value;
            version = NormalizeNuGetVersion(version);
            if (version is null) continue;

            result.Add(new LockedPackage("NuGet", name.Trim(), version, true));
        }

        return result;
    }

    private static List<LockedPackage> ParsePackagesConfig(string content)
    {
        var result = new List<LockedPackage>();

        foreach (var package in XDocument.Parse(content).Descendants().Where(e => e.Name.LocalName == "package"))
        {
            var id = (string?)package.Attribute("id");
            var version = NormalizeNuGetVersion((string?)package.Attribute("version"));
            if (!string.IsNullOrWhiteSpace(id) && version is not null)
                result.Add(new LockedPackage("NuGet", id.Trim(), version, true));
        }

        return result;
    }

    /// <summary>
    /// "13.0.1" stays; "[13.0.1]" and "[13.0.1, )" become "13.0.1" (NuGet resolves the lowest matching version).
    /// Floating versions such as "10.*" are kept as written so that moving to "11.*" is seen as a change; they cannot be
    /// looked up in the vulnerability database, and the report says so. MSBuild properties "$(Foo)" cannot be resolved
    /// from the file and return null.
    /// </summary>
    private static string? NormalizeNuGetVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var version = raw.Trim();
        if (version.Contains("$(", StringComparison.Ordinal)) return null;

        if (version.StartsWith('[') || version.StartsWith('('))
        {
            version = version.TrimStart('[', '(').TrimEnd(']', ')');
            var comma = version.IndexOf(',');
            if (comma >= 0) version = version[..comma];
            version = version.Trim();
        }

        return version.Length == 0 ? null : version;
    }

    // ── Maven ───────────────────────────────────────────────

    private static List<LockedPackage> ParsePom(string content)
    {
        var document = XDocument.Parse(content);
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);

        var root = document.Root;
        if (root is not null)
        {
            foreach (var property in root.Elements().Where(e => e.Name.LocalName == "properties").SelectMany(e => e.Elements()))
                properties[property.Name.LocalName] = property.Value.Trim();

            var projectVersion = root.Elements().FirstOrDefault(e => e.Name.LocalName == "version")?.Value.Trim();
            if (projectVersion is not null) properties["project.version"] = projectVersion;
        }

        var result = new List<LockedPackage>();
        foreach (var dependency in document.Descendants().Where(e => e.Name.LocalName == "dependency"))
        {
            // Build plugin dependencies are tooling, not application dependencies
            if (dependency.Ancestors().Any(a => a.Name.LocalName is "plugin" or "plugins" or "pluginManagement")) continue;

            string? Child(string name) => dependency.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

            var group = Child("groupId");
            var artifact = Child("artifactId");
            var version = ResolveMavenProperties(Child("version"), properties);
            if (string.IsNullOrEmpty(group) || string.IsNullOrEmpty(artifact) || version is null) continue;

            // Ranges such as [1.0,2.0) and SNAPSHOTs are not releases we can analyze
            if (version.StartsWith('[') || version.StartsWith('(') || version.EndsWith("-SNAPSHOT", StringComparison.OrdinalIgnoreCase)) continue;

            result.Add(new LockedPackage("Maven", $"{group}:{artifact}", version, true));
        }

        return result;
    }

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex MavenProperty();

    private static string? ResolveMavenProperties(string? value, Dictionary<string, string> properties)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        // A few passes cover properties defined in terms of other properties
        for (var pass = 0; pass < 5 && value.Contains("${", StringComparison.Ordinal); pass++)
            value = MavenProperty().Replace(value, m => properties.TryGetValue(m.Groups[1].Value, out var resolved) ? resolved : m.Value);

        return value.Contains("${", StringComparison.Ordinal) ? null : value;
    }

    // ── pip ─────────────────────────────────────────────────

    [GeneratedRegex(@"^(?<name>[A-Za-z0-9][A-Za-z0-9_.\-]*)(\[[^\]]*\])?\s*(?<op>===|==|~=|>=|<=|!=|>|<)\s*(?<version>[0-9][^\s,;#]*)")]
    private static partial Regex RequirementLine();

    private static List<LockedPackage> ParseRequirements(string content)
    {
        var result = new List<LockedPackage>();

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('-') || line.Contains("://", StringComparison.Ordinal)) continue;

            var match = RequirementLine().Match(line);
            if (!match.Success) continue;

            // With several constraints the first one names the version the package is anchored to
            result.Add(new LockedPackage("pip", match.Groups["name"].Value, match.Groups["version"].Value, true));
        }

        return result;
    }

    // ── Go ──────────────────────────────────────────────────

    private static List<LockedPackage> ParseGoMod(string content)
    {
        var result = new List<LockedPackage>();
        var inRequireBlock = false;

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("//", StringComparison.Ordinal)) continue;

            if (inRequireBlock)
            {
                if (line.StartsWith(')')) { inRequireBlock = false; continue; }
                AddGoRequirement(line, result);
                continue;
            }

            if (line.StartsWith("require (", StringComparison.Ordinal) || line == "require(")
                inRequireBlock = true;
            else if (line.StartsWith("require ", StringComparison.Ordinal))
                AddGoRequirement(line["require ".Length..].Trim(), result);
        }

        return result;
    }

    private static void AddGoRequirement(string line, List<LockedPackage> result)
    {
        var indirect = line.Contains("// indirect", StringComparison.Ordinal);
        var comment = line.IndexOf("//", StringComparison.Ordinal);
        var parts = (comment >= 0 ? line[..comment] : line).Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length >= 2)
            result.Add(new LockedPackage("Go", parts[0], parts[1], !indirect));
    }
}
