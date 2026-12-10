using System.Text.Json;
using System.Text.RegularExpressions;
using DependencyIntelligence.Core.Models;

namespace DependencyIntelligence.PrAgent;

/// <summary>
/// A package version resolved by a lockfile. <see cref="IsDirect"/> is null when the format does not say.
/// </summary>
public sealed record LockedPackage(string Ecosystem, string Name, string Version, bool? IsDirect);

/// <summary>
/// Reads the fully resolved dependency set (including transitive dependencies) from lockfiles.
/// Supported: npm <c>package-lock.json</c> (v1, v2, v3), NuGet <c>packages.lock.json</c>, <c>Cargo.lock</c>
/// and Poetry's <c>poetry.lock</c>. Not yet supported: yarn.lock, pnpm-lock.yaml, Pipfile.lock, go.sum.
/// </summary>
public static partial class LockfileParser
{
    private static readonly HashSet<string> LockfileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "packages.lock.json", "Cargo.lock", "poetry.lock",
        "yarn.lock", "pnpm-lock.yaml", "Pipfile.lock", "go.sum"
    };

    public static bool IsLockfile(string path) => LockfileNames.Contains(Path.GetFileName(path));

    /// <summary>
    /// Parses a lockfile. Throws <see cref="FormatException"/> when the content is malformed, so a broken
    /// lockfile is reported instead of silently looking like "nothing changed".
    /// </summary>
    public static IReadOnlyList<LockedPackage> Parse(string path, string content)
    {
        var fileName = Path.GetFileName(path).ToLowerInvariant();

        try
        {
            return fileName switch
            {
                "package-lock.json" => ParseNpm(content),
                "packages.lock.json" => ParseNuGet(content),
                "cargo.lock" => ParseToml(content, "Cargo", requireSource: true),
                "poetry.lock" => ParseToml(content, "pip", requireSource: false),
                "yarn.lock" => ParseYarn(content),
                "pnpm-lock.yaml" => ParsePnpm(content),
                "pipfile.lock" => ParsePipfileLock(content),
                "go.sum" => ParseGoSum(content),
                _ => []
            };
        }
        catch (JsonException ex)
        {
            throw new FormatException($"{path} is not valid JSON: {ex.Message}", ex);
        }
    }

    // ── npm ─────────────────────────────────────────────────

    private static List<LockedPackage> ParseNpm(string content)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowTrailingCommas = true });
        var root = document.RootElement;
        var result = new List<LockedPackage>();

        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("package-lock.json must contain a JSON object");

        // lockfileVersion 2 and 3: flat "packages" map keyed by install path
        if (root.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Object)
        {
            var directNames = new HashSet<string>(StringComparer.Ordinal);
            if (packages.TryGetProperty("", out var rootPackage))
            {
                foreach (var section in new[] { "dependencies", "devDependencies", "optionalDependencies", "peerDependencies" })
                {
                    if (rootPackage.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
                        directNames.UnionWith(deps.EnumerateObject().Select(p => p.Name));
                }
            }

            foreach (var entry in packages.EnumerateObject())
            {
                if (entry.Name.Length == 0) continue; // the project itself
                if (entry.Value.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.True) continue;
                if (!entry.Value.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String) continue;

                const string marker = "node_modules/";
                var markerAt = entry.Name.LastIndexOf(marker, StringComparison.Ordinal);
                if (markerAt < 0) continue;

                var name = entry.Name[(markerAt + marker.Length)..];
                var isTopLevel = markerAt == 0;
                result.Add(new LockedPackage("npm", name, versionElement.GetString()!, isTopLevel && directNames.Contains(name)));
            }

            return result;
        }

        // lockfileVersion 1: nested "dependencies" tree
        if (root.TryGetProperty("dependencies", out var tree) && tree.ValueKind == JsonValueKind.Object)
            CollectNpmV1(tree, result);

        return result;
    }

    private static void CollectNpmV1(JsonElement dependencies, List<LockedPackage> result)
    {
        foreach (var entry in dependencies.EnumerateObject())
        {
            if (entry.Value.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String)
                result.Add(new LockedPackage("npm", entry.Name, version.GetString()!, null));

            if (entry.Value.TryGetProperty("dependencies", out var nested) && nested.ValueKind == JsonValueKind.Object)
                CollectNpmV1(nested, result);
        }
    }

    // ── NuGet ───────────────────────────────────────────────

    private static List<LockedPackage> ParseNuGet(string content)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowTrailingCommas = true });
        var found = new Dictionary<(string Name, string Version), bool>();

        if (document.RootElement.TryGetProperty("dependencies", out var frameworks) && frameworks.ValueKind == JsonValueKind.Object)
        {
            foreach (var framework in frameworks.EnumerateObject())
            {
                if (framework.Value.ValueKind != JsonValueKind.Object) continue;

                foreach (var package in framework.Value.EnumerateObject())
                {
                    var type = package.Value.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                    if (string.Equals(type, "Project", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!package.Value.TryGetProperty("resolved", out var resolved) || resolved.ValueKind != JsonValueKind.String) continue;

                    var key = (package.Name, resolved.GetString()!);
                    var isDirect = string.Equals(type, "Direct", StringComparison.OrdinalIgnoreCase);
                    found[key] = found.TryGetValue(key, out var already) ? already || isDirect : isDirect;
                }
            }
        }

        return found.Select(f => new LockedPackage("NuGet", f.Key.Name, f.Key.Version, f.Value)).ToList();
    }

    // ── yarn.lock (v1 and Berry), pnpm-lock.yaml, Pipfile.lock, go.sum ──

    private static List<LockedPackage> ParseYarn(string content)
    {
        var result = new List<LockedPackage>();
        string? name = null;

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.Length == 0 || rawLine[0] == '#') continue;

            // A top-level line ending in ':' starts an entry: "lodash@^4.17.20", lodash@^4.17.21:
            if (!char.IsWhiteSpace(rawLine[0]) && rawLine.TrimEnd().EndsWith(':'))
            {
                name = YarnPackageName(rawLine.TrimEnd().TrimEnd(':'));
                continue;
            }

            if (name is null) continue;

            var line = rawLine.Trim();
            if (line.StartsWith("version ", StringComparison.Ordinal) || line.StartsWith("version:", StringComparison.Ordinal))
            {
                var version = line["version".Length..].Trim(' ', ':', '"');
                if (version.Length > 0) result.Add(new LockedPackage("npm", name, version, null));
                name = null;
            }
        }

        return result;
    }

    private static string? YarnPackageName(string key)
    {
        var spec = key.Split(',')[0].Trim().Trim('"');
        if (spec.Contains("@workspace:", StringComparison.Ordinal)) return null; // the project itself

        // The version range follows the last '@'; a leading '@' belongs to a scope
        var at = spec.LastIndexOf('@');
        return at > 0 ? spec[..at] : null;
    }

    private static List<LockedPackage> ParsePnpm(string content)
    {
        var result = new List<LockedPackage>();
        var inPackages = false;

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.Length == 0 || rawLine.TrimStart().StartsWith('#')) continue;

            if (!char.IsWhiteSpace(rawLine[0]))
            {
                // Only "packages:" lists each package once; "snapshots:" (lockfile v9) repeats them with peer suffixes
                inPackages = rawLine.TrimEnd() == "packages:";
                continue;
            }

            // Package keys sit exactly two spaces deep
            if (!inPackages || !rawLine.StartsWith("  ", StringComparison.Ordinal) || rawLine.StartsWith("   ", StringComparison.Ordinal)) continue;

            var key = rawLine.Trim();
            if (!key.EndsWith(':')) continue;

            key = key.TrimEnd(':').Trim('\'', '"').TrimStart('/');
            var peers = key.IndexOf('(');
            if (peers >= 0) key = key[..peers];

            var at = key.LastIndexOf('@');
            if (at > 0 && at + 1 < key.Length && char.IsDigit(key[at + 1]))
            {
                result.Add(new LockedPackage("npm", key[..at], key[(at + 1)..], null)); // lockfile v6+: name@version
                continue;
            }

            var slash = key.LastIndexOf('/');
            if (slash > 0 && slash + 1 < key.Length && char.IsDigit(key[slash + 1]))
                result.Add(new LockedPackage("npm", key[..slash], key[(slash + 1)..], null)); // lockfile v5: name/version
        }

        return result;
    }

    private static List<LockedPackage> ParsePipfileLock(string content)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowTrailingCommas = true });
        var result = new List<LockedPackage>();

        foreach (var section in new[] { "default", "develop" })
        {
            if (!document.RootElement.TryGetProperty(section, out var packages) || packages.ValueKind != JsonValueKind.Object) continue;

            foreach (var package in packages.EnumerateObject())
            {
                // Packages installed from git or a path have no version
                if (!package.Value.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String) continue;

                result.Add(new LockedPackage("pip", package.Name, version.GetString()!.TrimStart('=', ' '), null));
            }
        }

        return result;
    }

    private static List<LockedPackage> ParseGoSum(string content)
    {
        var found = new HashSet<(string Module, string Version)>();

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            var parts = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            // "module v1.2.3/go.mod h1:..." only hashes the module file of a version that may never be built
            if (parts[1].EndsWith("/go.mod", StringComparison.Ordinal)) continue;

            found.Add((parts[0], parts[1]));
        }

        return found.Select(f => new LockedPackage("Go", f.Module, f.Version, null)).ToList();
    }

    // ── TOML lockfiles (Cargo.lock, poetry.lock) ────────────

    [GeneratedRegex("""^(name|version|source)\s*=\s*"(.*)"\s*$""")]
    private static partial Regex TomlStringKey();

    private static List<LockedPackage> ParseToml(string content, string ecosystem, bool requireSource)
    {
        var result = new List<LockedPackage>();
        string? name = null, version = null, source = null;
        var inPackage = false;

        void Flush()
        {
            // Cargo workspace members have no source: they are this repository's own crates, not dependencies
            if (inPackage && name is not null && version is not null && (!requireSource || source is not null))
                result.Add(new LockedPackage(ecosystem, name, version, null));
            name = version = source = null;
        }

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("[[", StringComparison.Ordinal))
            {
                Flush();
                inPackage = line == "[[package]]";
                continue;
            }

            if (line.StartsWith('[')) // another table, e.g. [package.dependencies]: keep the current package open
                continue;

            if (!inPackage) continue;

            var match = TomlStringKey().Match(line);
            if (!match.Success) continue;

            switch (match.Groups[1].Value)
            {
                case "name": name = match.Groups[2].Value; break;
                case "version": version = match.Groups[2].Value; break;
                case "source": source = match.Groups[2].Value; break;
            }
        }

        Flush();
        return result;
    }
}

/// <summary>
/// Compares a lockfile before and after a change to find every package that was added, removed or moved.
/// </summary>
public static class LockfileComparer
{
    /// <param name="baseContent">The lockfile on the target branch, or null if it did not exist.</param>
    /// <param name="headContent">The lockfile in the pull request, or null if it was deleted.</param>
    public static IReadOnlyList<DependencyChange> Compare(string path, string? baseContent, string? headContent)
    {
        if (baseContent is null && headContent is null) return [];

        var before = baseContent is null ? [] : LockfileParser.Parse(path, baseContent);
        var after = headContent is null ? [] : LockfileParser.Parse(path, headContent);
        return PackageSetComparer.Compare(before, after);
    }
}

/// <summary>
/// Finds the packages that were added, removed or moved between two sets of resolved or declared packages.
/// Shared by lockfile and manifest comparison.
/// </summary>
public static class PackageSetComparer
{
    public static IReadOnlyList<DependencyChange> Compare(IReadOnlyList<LockedPackage> before, IReadOnlyList<LockedPackage> after)
    {
        var beforeByName = before.GroupBy(p => (p.Ecosystem, p.Name)).ToDictionary(g => g.Key, g => g.ToList());
        var afterByName = after.GroupBy(p => (p.Ecosystem, p.Name)).ToDictionary(g => g.Key, g => g.ToList());

        var changes = new List<DependencyChange>();

        foreach (var key in beforeByName.Keys.Union(afterByName.Keys).OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
        {
            beforeByName.TryGetValue(key, out var oldEntries);
            afterByName.TryGetValue(key, out var newEntries);

            var oldVersions = (oldEntries ?? []).Select(p => p.Version).Distinct().ToList();
            var newVersions = (newEntries ?? []).Select(p => p.Version).Distinct().ToList();

            var removed = oldVersions.Except(newVersions).OrderBy(v => v, Comparer<string>.Create(VersionComparison.Compare)).ToList();
            var added = newVersions.Except(oldVersions).OrderBy(v => v, Comparer<string>.Create(VersionComparison.Compare)).ToList();

            bool? TransitiveFlag(IEnumerable<LockedPackage>? entries)
            {
                var direct = entries?.Select(e => e.IsDirect).ToList();
                if (direct is null || direct.Count == 0 || direct.All(d => d is null)) return null;
                return !direct.Any(d => d == true);
            }

            var transitiveAfter = TransitiveFlag(newEntries);
            var transitiveBefore = TransitiveFlag(oldEntries);

            var paired = Math.Min(removed.Count, added.Count);
            for (var i = 0; i < paired; i++)
            {
                changes.Add(new DependencyChange
                {
                    PackageName = key.Name,
                    Ecosystem = key.Ecosystem,
                    ChangeType = VersionComparison.Compare(added[i], removed[i]) >= 0 ? ChangeType.Upgraded : ChangeType.Downgraded,
                    OldVersion = removed[i],
                    NewVersion = added[i],
                    IsTransitive = transitiveAfter
                });
            }

            foreach (var version in added.Skip(paired))
            {
                changes.Add(new DependencyChange
                {
                    PackageName = key.Name, Ecosystem = key.Ecosystem, ChangeType = ChangeType.Added,
                    NewVersion = version, IsTransitive = transitiveAfter
                });
            }

            foreach (var version in removed.Skip(paired))
            {
                changes.Add(new DependencyChange
                {
                    PackageName = key.Name, Ecosystem = key.Ecosystem, ChangeType = ChangeType.Removed,
                    OldVersion = version, IsTransitive = transitiveBefore
                });
            }
        }

        return changes;
    }
}
