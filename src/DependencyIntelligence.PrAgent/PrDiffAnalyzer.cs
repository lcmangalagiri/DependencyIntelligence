namespace DependencyIntelligence.PrAgent;

/// <summary>
/// Reads dependency changes from the diff of a file. This is the fallback for files without a whole-file parser
/// (see <see cref="ManifestParser"/> and <see cref="LockfileParser"/>, which are preferred when the file's contents
/// are available) and the primary path for: *.vcxproj, Cargo.toml, vcpkg.json, conanfile.txt, conanfile.py and
/// CMakeLists.txt. It also handles the other manifest types when only a diff is available, for example when
/// running locally on .diff files.
/// </summary>
public sealed class PrDiffAnalyzer
{
    /// <summary>
    /// Parse dependency changes from raw diff content of lock/project files.
    /// </summary>
    public IReadOnlyList<DependencyChange> AnalyzeDiff(string filePath, string diffContent)
    {
        diffContent = diffContent.Replace("\r\n", "\n").Replace('\r', '\n');
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        var fileName = Path.GetFileName(filePath).ToLowerInvariant();

        return fileName switch
        {
            "directory.packages.props" => ParseMsBuildPackageVersions(diffContent),
            "package.json" => ParseNpmChanges(diffContent),
            "requirements.txt" => ParsePipChanges(diffContent),
            "vcpkg.json" => ParseVcpkgChanges(diffContent),
            "conanfile.txt" => ParseConanTxtChanges(diffContent),
            "conanfile.py" => ParseConanPyChanges(diffContent),
            "cmakelists.txt" => ParseCMakeChanges(diffContent),
            "cargo.toml" => ParseCargoTomlChanges(diffContent),
            _ when extension is ".csproj" or ".vbproj" or ".fsproj" => ParseMsBuildChanges(diffContent),
            _ when extension is ".vcxproj" => ParseVcxprojChanges(diffContent),
            _ => []
        };
    }

    /// <summary>
    /// Detect which files in a PR changeset are dependency-related.
    /// </summary>
    public static bool IsDependencyFile(string filePath)
    {
        var fileName = Path.GetFileName(filePath).ToLowerInvariant();
        var extension = Path.GetExtension(filePath).ToLowerInvariant();

        return fileName is "package.json" or "package-lock.json"
            or "requirements.txt" or "pyproject.toml"
            or "pom.xml" or "directory.packages.props"
            or "packages.config" or "global.json"
            or "vcpkg.json" or "conanfile.txt" or "conanfile.py"
            or "cmakelists.txt" or "cargo.toml"
            or "packages.lock.json" or "cargo.lock" or "poetry.lock"
            or "yarn.lock" or "pnpm-lock.yaml" or "pipfile.lock" or "go.sum" or "go.mod" or "directory.build.props"
            || extension is ".csproj" or ".vbproj" or ".fsproj" or ".vcxproj";
    }

    private static List<DependencyChange> ParseMsBuildChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (!trimmed.Contains("PackageReference", StringComparison.OrdinalIgnoreCase))
                continue;

            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");

            if (!isAdded && !isRemoved) continue;

            var (name, version) = ExtractPackageReference(trimmed);
            if (name is null) continue;

            changes.Add(new DependencyChange
            {
                PackageName = name,
                Ecosystem = "NuGet",
                ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                NewVersion = isAdded ? version : null,
                OldVersion = isRemoved ? version : null
            });
        }

        // Match added/removed pairs as upgrades
        return ConsolidateChanges(changes);
    }

    private static List<DependencyChange> ParseMsBuildPackageVersions(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (!trimmed.Contains("PackageVersion", StringComparison.OrdinalIgnoreCase))
                continue;

            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            var (name, version) = ExtractPackageVersion(trimmed);
            if (name is null) continue;

            changes.Add(new DependencyChange
            {
                PackageName = name,
                Ecosystem = "NuGet",
                ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                NewVersion = isAdded ? version : null,
                OldVersion = isRemoved ? version : null
            });
        }

        return ConsolidateChanges(changes);
    }

    private static List<DependencyChange> ParseNpmChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');
        var inDependencies = false;

        foreach (var line in lines)
        {
            if (line.Contains("\"dependencies\"") || line.Contains("\"devDependencies\""))
            {
                inDependencies = true;
                continue;
            }

            if (!inDependencies) continue;
            if (line.TrimStart().StartsWith('}')) { inDependencies = false; continue; }

            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            var (name, version) = ExtractJsonDependency(line);
            if (name is null) continue;

            changes.Add(new DependencyChange
            {
                PackageName = name,
                Ecosystem = "npm",
                ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                NewVersion = isAdded ? version : null,
                OldVersion = isRemoved ? version : null
            });
        }

        return ConsolidateChanges(changes);
    }

    private static List<DependencyChange> ParsePipChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');

        foreach (var line in lines)
        {
            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            var content = line[1..].Trim();
            if (string.IsNullOrEmpty(content) || content.StartsWith('#')) continue;

            var parts = content.Split(['=', '>', '<', '~', '!'], StringSplitOptions.RemoveEmptyEntries);
            var name = parts[0].Trim();
            var version = parts.Length > 1 ? parts[^1].Trim() : null;

            changes.Add(new DependencyChange
            {
                PackageName = name,
                Ecosystem = "pip",
                ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                NewVersion = isAdded ? version : null,
                OldVersion = isRemoved ? version : null
            });
        }

        return ConsolidateChanges(changes);
    }

    private static List<DependencyChange> ConsolidateChanges(List<DependencyChange> raw)
    {
        var result = new List<DependencyChange>();
        var grouped = raw.GroupBy(c => c.PackageName, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var removed = group.FirstOrDefault(c => c.ChangeType == ChangeType.Removed);
            var added = group.FirstOrDefault(c => c.ChangeType == ChangeType.Added);

            if (removed is not null && added is not null)
            {
                result.Add(new DependencyChange
                {
                    PackageName = group.Key,
                    Ecosystem = added.Ecosystem,
                    ChangeType = ChangeType.Upgraded,
                    OldVersion = removed.OldVersion,
                    NewVersion = added.NewVersion
                });
            }
            else
            {
                result.AddRange(group);
            }
        }

        return result;
    }

    private static (string? Name, string? Version) ExtractPackageReference(string line)
    {
        var includeIdx = line.IndexOf("Include=\"", StringComparison.OrdinalIgnoreCase);
        if (includeIdx < 0) return (null, null);

        var nameStart = includeIdx + 9;
        var nameEnd = line.IndexOf('"', nameStart);
        if (nameEnd < 0) return (null, null);
        var name = line[nameStart..nameEnd];

        var versionIdx = line.IndexOf("Version=\"", StringComparison.OrdinalIgnoreCase);
        string? version = null;
        if (versionIdx >= 0)
        {
            var vStart = versionIdx + 9;
            var vEnd = line.IndexOf('"', vStart);
            if (vEnd > vStart) version = line[vStart..vEnd];
        }

        return (name, version);
    }

    private static (string? Name, string? Version) ExtractPackageVersion(string line)
    {
        var includeIdx = line.IndexOf("Include=\"", StringComparison.OrdinalIgnoreCase);
        if (includeIdx < 0) return (null, null);

        var nameStart = includeIdx + 9;
        var nameEnd = line.IndexOf('"', nameStart);
        if (nameEnd < 0) return (null, null);
        var name = line[nameStart..nameEnd];

        var versionIdx = line.IndexOf("Version=\"", StringComparison.OrdinalIgnoreCase);
        string? version = null;
        if (versionIdx >= 0)
        {
            var vStart = versionIdx + 9;
            var vEnd = line.IndexOf('"', vStart);
            if (vEnd > vStart) version = line[vStart..vEnd];
        }

        return (name, version);
    }

    private static (string? Name, string? Version) ExtractJsonDependency(string line)
    {
        var content = line.TrimStart(['+', '-', ' ']);
        var colonIdx = content.IndexOf(':');
        if (colonIdx < 0) return (null, null);

        var name = content[..colonIdx].Trim().Trim('"');
        var version = content[(colonIdx + 1)..].Trim().Trim(['"', ',', ' ', '^', '~']);

        return string.IsNullOrEmpty(name) ? (null, null) : (name, version);
    }

    // ═══════════════════════════════════════════════════════════
    // Native/C++ Project Parsers
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// Parse .vcxproj files for NuGet PackageReference and native project references.
    /// Also detects Import of .props/.targets from NuGet packages.
    /// </summary>
    private static List<DependencyChange> ParseVcxprojChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            // PackageReference in vcxproj (NuGet native packages)
            if (trimmed.Contains("PackageReference", StringComparison.OrdinalIgnoreCase))
            {
                var (name, version) = ExtractPackageReference(trimmed);
                if (name is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = name,
                        Ecosystem = "NuGet-Native",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? version : null,
                        OldVersion = isRemoved ? version : null
                    });
                }
            }
            // Import of NuGet package .props/.targets (packages.config style)
            else if (trimmed.Contains("Import Project=", StringComparison.OrdinalIgnoreCase)
                && trimmed.Contains("packages", StringComparison.OrdinalIgnoreCase))
            {
                var packageName = ExtractNuGetImportPackageName(trimmed);
                if (packageName is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = packageName,
                        Ecosystem = "NuGet-Native",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? ExtractVersionFromPath(trimmed) : null,
                        OldVersion = isRemoved ? ExtractVersionFromPath(trimmed) : null
                    });
                }
            }
        }

        return ConsolidateChanges(changes);
    }

    /// <summary>
    /// Parse vcpkg.json manifest for C/C++ library dependencies.
    /// Format: { "dependencies": ["lib1", {"name": "lib2", "version>=": "1.0"}] }
    /// </summary>
    private static List<DependencyChange> ParseVcpkgChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');
        var inDependencies = false;

        foreach (var line in lines)
        {
            if (line.Contains("\"dependencies\"")) { inDependencies = true; continue; }
            if (line.Contains("\"overrides\"")) { inDependencies = true; continue; }

            var trimmed = line.TrimStart(['+', '-', ' ', '\t']);
            if (trimmed.StartsWith(']')) { inDependencies = false; continue; }
            if (!inDependencies) continue;

            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            // Simple string dependency: "zlib"
            if (trimmed.StartsWith('"') && !trimmed.Contains(':'))
            {
                var name = trimmed.Trim(['"', ',', ' ']);
                if (!string.IsNullOrEmpty(name))
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = name,
                        Ecosystem = "vcpkg",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? "latest" : null,
                        OldVersion = isRemoved ? "latest" : null
                    });
                }
            }
            // Object dependency: {"name": "openssl", "version>=": "3.0"}
            else if (trimmed.Contains("\"name\""))
            {
                var name = ExtractJsonValue(trimmed, "name");
                var version = ExtractJsonValue(line, "version>=")
                    ?? ExtractJsonValue(line, "version");
                if (name is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = name,
                        Ecosystem = "vcpkg",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? (version ?? "latest") : null,
                        OldVersion = isRemoved ? (version ?? "latest") : null
                    });
                }
            }
            // Overrides: {"name": "lib", "version": "1.2.3"}
            else if (trimmed.Contains("\"version\""))
            {
                var name = ExtractJsonValue(trimmed, "name");
                var version = ExtractJsonValue(trimmed, "version");
                if (name is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = name,
                        Ecosystem = "vcpkg",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? version : null,
                        OldVersion = isRemoved ? version : null
                    });
                }
            }
        }

        return ConsolidateChanges(changes);
    }

    /// <summary>
    /// Parse conanfile.txt for Conan C++ package manager dependencies.
    /// Format:
    /// [requires]
    /// boost/1.82.0
    /// openssl/3.1.0
    /// </summary>
    private static List<DependencyChange> ParseConanTxtChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');
        var inRequires = false;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart(['+', '-', ' ']);

            if (trimmed.StartsWith('['))
            {
                inRequires = trimmed.Contains("requires", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inRequires) continue;

            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#')) continue;

            // Format: package/version or package/version@user/channel
            var slashIdx = trimmed.IndexOf('/');
            if (slashIdx > 0)
            {
                var name = trimmed[..slashIdx];
                var versionPart = trimmed[(slashIdx + 1)..];
                var atIdx = versionPart.IndexOf('@');
                var version = atIdx > 0 ? versionPart[..atIdx] : versionPart.Trim();

                changes.Add(new DependencyChange
                {
                    PackageName = name,
                    Ecosystem = "Conan",
                    ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                    NewVersion = isAdded ? version : null,
                    OldVersion = isRemoved ? version : null
                });
            }
        }

        return ConsolidateChanges(changes);
    }

    /// <summary>
    /// Parse conanfile.py for Conan dependencies declared via requires attribute.
    /// Format: requires = "boost/1.82.0", "openssl/3.1.0"
    ///    or:  self.requires("boost/1.82.0")
    /// </summary>
    private static List<DependencyChange> ParseConanPyChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');

        foreach (var line in lines)
        {
            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            var trimmed = line.TrimStart(['+', '-', ' ', '\t']);

            // self.requires("package/version")
            if (trimmed.Contains("requires(", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("tool_requires(", StringComparison.OrdinalIgnoreCase))
            {
                var (name, version) = ExtractConanPyRequires(trimmed);
                if (name is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = name,
                        Ecosystem = "Conan",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? version : null,
                        OldVersion = isRemoved ? version : null
                    });
                }
            }
            // requires = "pkg/ver" or requires = ("pkg/ver", ...)
            else if (trimmed.Contains("requires", StringComparison.OrdinalIgnoreCase)
                && trimmed.Contains('/'))
            {
                foreach (var dep in ExtractConanRequiresList(trimmed))
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = dep.Name,
                        Ecosystem = "Conan",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? dep.Version : null,
                        OldVersion = isRemoved ? dep.Version : null
                    });
                }
            }
        }

        return ConsolidateChanges(changes);
    }

    /// <summary>
    /// Parse CMakeLists.txt for find_package, FetchContent, and ExternalProject dependencies.
    /// </summary>
    private static List<DependencyChange> ParseCMakeChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');

        foreach (var line in lines)
        {
            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            var trimmed = line.TrimStart(['+', '-', ' ', '\t']);

            // find_package(OpenSSL 3.0 REQUIRED)
            if (trimmed.StartsWith("find_package(", StringComparison.OrdinalIgnoreCase))
            {
                var (name, version) = ExtractCMakeFindPackage(trimmed);
                if (name is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = name,
                        Ecosystem = "CMake",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? version : null,
                        OldVersion = isRemoved ? version : null
                    });
                }
            }
            // FetchContent_Declare(googletest GIT_TAG v1.14.0 ...)
            else if (trimmed.StartsWith("FetchContent_Declare(", StringComparison.OrdinalIgnoreCase))
            {
                var (name, version) = ExtractCMakeFetchContent(trimmed);
                if (name is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = name,
                        Ecosystem = "CMake-FetchContent",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? version : null,
                        OldVersion = isRemoved ? version : null
                    });
                }
            }
            // GIT_TAG in FetchContent blocks (multi-line)
            else if (trimmed.Contains("GIT_TAG", StringComparison.OrdinalIgnoreCase))
            {
                var version = ExtractCMakeGitTag(trimmed);
                if (version is not null)
                {
                    changes.Add(new DependencyChange
                    {
                        PackageName = "(FetchContent)",
                        Ecosystem = "CMake-FetchContent",
                        ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                        NewVersion = isAdded ? version : null,
                        OldVersion = isRemoved ? version : null
                    });
                }
            }
        }

        return ConsolidateChanges(changes);
    }

    // ═══════════════════════════════════════════════════════════
    // Rust/Cargo Parser
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// Parse Cargo.toml for Rust crate dependencies.
    /// Supports: [dependencies], [dev-dependencies], [build-dependencies] sections.
    /// Formats: crate = "version", crate = { version = "x.y" }, crate.version = "x.y"
    /// </summary>
    private static List<DependencyChange> ParseCargoTomlChanges(string diff)
    {
        var changes = new List<DependencyChange>();
        var lines = diff.Split('\n');
        var inDependencies = false;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart(['+', '-', ' ', '\t']);

            // Track section headers
            if (trimmed.StartsWith('['))
            {
                inDependencies = trimmed.Contains("dependencies", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inDependencies) continue;

            var isAdded = line.StartsWith('+') && !line.StartsWith("+++");
            var isRemoved = line.StartsWith('-') && !line.StartsWith("---");
            if (!isAdded && !isRemoved) continue;

            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#')) continue;

            var equalsIdx = trimmed.IndexOf('=');
            if (equalsIdx <= 0) continue;

            var name = trimmed[..equalsIdx].Trim();
            var valueStr = trimmed[(equalsIdx + 1)..].Trim();

            // Skip sub-keys like crate.features = [...]
            if (name.Contains('.') && !name.EndsWith(".version"))
                continue;

            // Handle dotted key: crate.version = "x.y"
            if (name.EndsWith(".version"))
            {
                name = name[..^8]; // remove .version
                var version = valueStr.Trim('"');
                changes.Add(new DependencyChange
                {
                    PackageName = name,
                    Ecosystem = "Cargo",
                    ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                    NewVersion = isAdded ? version : null,
                    OldVersion = isRemoved ? version : null
                });
                continue;
            }

            // Simple string version: crate = "1.0"
            if (valueStr.StartsWith('"'))
            {
                var version = valueStr.Trim('"');
                changes.Add(new DependencyChange
                {
                    PackageName = name,
                    Ecosystem = "Cargo",
                    ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                    NewVersion = isAdded ? version : null,
                    OldVersion = isRemoved ? version : null
                });
            }
            // Inline table: crate = { version = "1.0", features = [...] }
            else if (valueStr.StartsWith('{'))
            {
                var version = ExtractCargoInlineVersion(valueStr);
                changes.Add(new DependencyChange
                {
                    PackageName = name,
                    Ecosystem = "Cargo",
                    ChangeType = isAdded ? ChangeType.Added : ChangeType.Removed,
                    NewVersion = isAdded ? version : null,
                    OldVersion = isRemoved ? version : null
                });
            }
        }

        return ConsolidateChanges(changes);
    }

    private static string? ExtractCargoInlineVersion(string inlineTable)
    {
        // { version = "1.0", features = [...] }
        var versionKey = "version";
        var idx = inlineTable.IndexOf(versionKey, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        var afterKey = inlineTable[(idx + versionKey.Length)..];
        var equalsIdx = afterKey.IndexOf('=');
        if (equalsIdx < 0) return null;

        var afterEquals = afterKey[(equalsIdx + 1)..].TrimStart();
        if (!afterEquals.StartsWith('"')) return null;

        var endQuote = afterEquals.IndexOf('"', 1);
        return endQuote > 0 ? afterEquals[1..endQuote] : null;
    }

    // ═══════════════════════════════════════════════════════════
    // Native Helper Methods
    // ═══════════════════════════════════════════════════════════

    private static string? ExtractNuGetImportPackageName(string line)
    {
        // Extract package name from: <Import Project="..\packages\Pkg.Name.1.2.3\build\native\Pkg.Name.targets"
        var projectIdx = line.IndexOf("Project=\"", StringComparison.OrdinalIgnoreCase);
        if (projectIdx < 0) return null;

        var pathStart = projectIdx + 9;
        var pathEnd = line.IndexOf('"', pathStart);
        if (pathEnd < 0) return null;

        var path = line[pathStart..pathEnd];
        var packagesIdx = path.IndexOf("packages", StringComparison.OrdinalIgnoreCase);
        if (packagesIdx < 0) return null;

        // Path format: ..\packages\PackageName.Version\...
        var afterPackages = path[(packagesIdx + 9)..]; // skip "packages\"
        var nextSlash = afterPackages.IndexOfAny(['\\', '/']);
        if (nextSlash < 0) return null;

        var packageFolder = afterPackages[..nextSlash];
        // Split package folder into name and version at last dot-digit boundary
        for (int i = packageFolder.Length - 1; i > 0; i--)
        {
            if (packageFolder[i] == '.' && i + 1 < packageFolder.Length && char.IsDigit(packageFolder[i + 1]))
            {
                return packageFolder[..i];
            }
        }

        return packageFolder;
    }

    private static string? ExtractVersionFromPath(string line)
    {
        var projectIdx = line.IndexOf("Project=\"", StringComparison.OrdinalIgnoreCase);
        if (projectIdx < 0) return null;

        var pathStart = projectIdx + 9;
        var pathEnd = line.IndexOf('"', pathStart);
        if (pathEnd < 0) return null;

        var path = line[pathStart..pathEnd];
        var packagesIdx = path.IndexOf("packages", StringComparison.OrdinalIgnoreCase);
        if (packagesIdx < 0) return null;

        var afterPackages = path[(packagesIdx + 9)..];
        var nextSlash = afterPackages.IndexOfAny(['\\', '/']);
        if (nextSlash < 0) return null;

        var packageFolder = afterPackages[..nextSlash];
        for (int i = packageFolder.Length - 1; i > 0; i--)
        {
            if (packageFolder[i] == '.' && i + 1 < packageFolder.Length && char.IsDigit(packageFolder[i + 1]))
            {
                return packageFolder[(i + 1)..];
            }
        }

        return null;
    }

    private static string? ExtractJsonValue(string text, string key)
    {
        var keyPattern = $"\"{key}\"";
        var idx = text.IndexOf(keyPattern, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        var afterKey = text[(idx + keyPattern.Length)..];
        var colonIdx = afterKey.IndexOf(':');
        if (colonIdx < 0)
        {
            // Maybe it's : already included, try looking for quote
            var quoteIdx = afterKey.IndexOf('"');
            if (quoteIdx < 0) return null;
            var endQuote = afterKey.IndexOf('"', quoteIdx + 1);
            return endQuote > quoteIdx ? afterKey[(quoteIdx + 1)..endQuote] : null;
        }

        var valueStr = afterKey[(colonIdx + 1)..].TrimStart();
        if (valueStr.StartsWith('"'))
        {
            var endQuote = valueStr.IndexOf('"', 1);
            return endQuote > 0 ? valueStr[1..endQuote] : null;
        }

        return null;
    }

    private static (string? Name, string? Version) ExtractConanPyRequires(string line)
    {
        // self.requires("boost/1.82.0") or self.tool_requires("cmake/3.26")
        var openParen = line.IndexOf('(');
        var closeParen = line.IndexOf(')');
        if (openParen < 0 || closeParen <= openParen) return (null, null);

        var content = line[(openParen + 1)..closeParen].Trim().Trim('"', '\'');
        var slashIdx = content.IndexOf('/');
        if (slashIdx <= 0) return (content, null);

        return (content[..slashIdx], content[(slashIdx + 1)..]);
    }

    private static List<(string Name, string? Version)> ExtractConanRequiresList(string line)
    {
        var results = new List<(string, string?)>();
        var quoteChar = '"';

        int startIdx = 0;
        while (true)
        {
            var quoteStart = line.IndexOf(quoteChar, startIdx);
            if (quoteStart < 0) break;
            var quoteEnd = line.IndexOf(quoteChar, quoteStart + 1);
            if (quoteEnd < 0) break;

            var dep = line[(quoteStart + 1)..quoteEnd];
            var slashIdx = dep.IndexOf('/');
            if (slashIdx > 0)
            {
                results.Add((dep[..slashIdx], dep[(slashIdx + 1)..]));
            }

            startIdx = quoteEnd + 1;
        }

        return results;
    }

    private static (string? Name, string? Version) ExtractCMakeFindPackage(string line)
    {
        // find_package(OpenSSL 3.0 REQUIRED)
        var openParen = line.IndexOf('(');
        var closeParen = line.IndexOf(')');
        if (openParen < 0 || closeParen <= openParen) return (null, null);

        var content = line[(openParen + 1)..closeParen].Trim();
        var parts = content.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (null, null);

        var name = parts[0];
        string? version = null;

        // Version is typically the second token if it starts with a digit
        if (parts.Length > 1 && parts[1].Length > 0 && char.IsDigit(parts[1][0]))
            version = parts[1];

        return (name, version);
    }

    private static (string? Name, string? Version) ExtractCMakeFetchContent(string line)
    {
        // FetchContent_Declare(googletest GIT_TAG v1.14.0 ...)
        var openParen = line.IndexOf('(');
        if (openParen < 0) return (null, null);

        var content = line[(openParen + 1)..].TrimEnd(')').Trim();
        var parts = content.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (null, null);

        var name = parts[0];
        string? version = null;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals("GIT_TAG", StringComparison.OrdinalIgnoreCase))
            {
                version = parts[i + 1];
                break;
            }
        }

        return (name, version);
    }

    private static string? ExtractCMakeGitTag(string line)
    {
        var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals("GIT_TAG", StringComparison.OrdinalIgnoreCase))
                return parts[i + 1].TrimEnd(')');
        }
        return parts.Length > 1 ? parts[^1].TrimEnd(')') : null;
    }
}

public sealed class DependencyChange
{
    public required string PackageName { get; init; }
    public required string Ecosystem { get; init; }
    public ChangeType ChangeType { get; init; }
    public string? OldVersion { get; init; }
    public string? NewVersion { get; init; }

    /// <summary>
    /// True when a lockfile says this package is not a direct dependency, false when it is, null when unknown
    /// (manifest edits, or lockfile formats that do not distinguish).
    /// </summary>
    public bool? IsTransitive { get; init; }
}

public enum ChangeType
{
    Added,
    Removed,
    Upgraded,
    Downgraded
}
