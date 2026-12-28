# Contributing

Thanks for helping improve Dependency Intelligence.

## Setup

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) (the projects target `net10.0`).
2. `dotnet restore DependencyIntelligence.slnx`
3. `dotnet test DependencyIntelligence.slnx`

## Making a change

- Keep changes focused; one concern per pull request.
- Add or update tests next to the code you change. Tests live in `tests/DependencyIntelligence.Tests` (xUnit + FluentAssertions) and must not need network access; stub `HttpMessageHandler`, `IVulnerabilityService` or `IApiSurfaceComparer` instead. The API comparison tests build small real assemblies and class files in memory.
- Name files after the main type they contain.
- Run `dotnet build -warnaserror` locally before opening the pull request.
- After changing package references, regenerate the third-party license list with `pwsh scripts/update-third-party-notices.ps1` and commit the result. Prefer permissive licenses (MIT, Apache-2.0, BSD); mention any other license in the pull request.
- Do not add references the code does not use. A project or package reference that nothing in the project calls should be removed.

## Licensing of contributions

This project is licensed under the [Apache License 2.0](LICENSE). By submitting a contribution you agree that:

- It is licensed to the project and its users under Apache 2.0, including the patent grant in Section 3 (this is what Section 5 of the License already provides).
- You have the right to submit it. If you wrote it as part of your job, or with your employer's equipment or time, you have your employer's permission, because the employer may otherwise own it.
- You did not copy code you are not allowed to relicense, and you have listed any third-party code you included.

Please sign off your commits with the [Developer Certificate of Origin](https://developercertificate.org/), which certifies the points above:

```bash
git commit -s -m "Describe the change"   # adds: Signed-off-by: Your Name <you@example.com>
```

Forgot? Ticking the box in the pull request template is enough for now, and a maintainer may ask you to add the sign-off before merging. First-time contributors are welcome; do not let this stop you from opening a pull request.

## Good first areas

- **Public API comparison for more ecosystems**: NuGet and Maven are done (`src/DependencyIntelligence.RiskEngine/ApiSurface`). npm packages that ship `.d.ts` files and Rust crates are the natural next ones: implement `IApiSurfaceComparer` for an ecosystem and add it to the composite in the PR agent and in the API (`Program.cs` in each). Detecting made-sealed types and interface additions is also open.
- **Whole-file parsing for the remaining manifests**: `Cargo.toml`, `vcpkg.json`, Conan and CMake files, and `*.vcxproj` still use the diff-based parsers (`PrDiffAnalyzer`). `package.json`, `.csproj`, `pom.xml`, `packages.config`, `requirements.txt` and `go.mod` already parse as whole files (`Manifests.cs`).
- **More lockfile formats**: see `Lockfiles.cs`. `Gemfile.lock`, `composer.lock` and others are not read yet.
- **Package health signals**: last release date, deprecation, maintainer count and OpenSSF Scorecard (for example from deps.dev) as extra risk factors.
- **SARIF output**, so findings appear in GitHub's code scanning view.
- **Vulnerability data**: C/C++ ecosystems have no OSV package-level coverage. A source for vcpkg/Conan advisories would close that gap.
- **CVSS**: OSV returns CVSS vector strings; severity is currently derived mainly from the advisory's own severity label. Computing the base score from the vector would improve accuracy.
- **Benchmark data**: run `tools/DependencyIntelligence.DatasetBuilder` (Dependabot and Renovate) over many repositories, review the labels, and publish the dataset with measured results (see `benchmarks/README.md`).
- **Storage**: a database-backed `IKnowledgeGraphService` or `IRiskHistoryStore`.
- **Wave checks**: `IWaveCheck` implementations for CI status or health probes.

## Reporting problems

Open an issue with the command you ran, the output, and the dependency file involved. For anything security-sensitive, contact the maintainers privately instead of filing a public issue.
