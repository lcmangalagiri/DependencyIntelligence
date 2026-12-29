# Dependency Intelligence

Risk, vulnerability and impact analysis for dependency changes in pull requests. It scores each change (breaking-change likelihood, known vulnerabilities from [OSV.dev](https://osv.dev), blast radius), reads lockfiles so transitive dependencies are covered, and gives automation a merge signal. It runs as a **GitHub Action / Azure Pipelines PR agent** and a CLI. An experimental REST API, MCP tool server, Semantic Kernel plugin and rollout planner share the same engine ([see below](#experimental-components)).

## What it does

On every pull request that changes a dependency, whether a person or a bot opened it, it answers: **how risky is this change, and can it merge without a human?**

- **A merge signal and a risk label** on every dependency PR (`low-risk`, `needs-review`, `blocked`), so automation can handle the quiet changes and route the rest to a person. See [Works with Dependabot and Renovate](#works-with-dependabot-and-renovate).
- **The fix, not just the finding.** When the target version has known advisories, the comment says which version clears them.
- **Evidence about breaking changes, not just version numbers.** For NuGet and Maven upgrades it compares the public API of the two versions, so a major bump that removed nothing is rated lower and a patch that removed an API is caught. See [Public API comparison](#public-api-comparison-nuget-and-maven).
- **Blast radius across repositories**, from an org-wide graph you build with `scan`. (Staged rollout planning for upgrades that touch many repos exists in the [experimental API](#experimental-components).)
- **Tunable and explainable.** Risk weights and the auto-merge limit live in a [policy file](#policy-file), and every score lists its reasons.
- **No account and no hosted service.** It runs in your CI. Only package names and versions are sent to OSV.dev.

It reads manifests and lockfiles (npm, yarn, pnpm, NuGet, Maven, Cargo, Poetry, Pipenv, pip and Go), so transitive dependencies are covered where a lockfile exists. Vulnerability data comes from OSV.dev. See [What is covered](#what-is-covered) for the exact limits.

An example comment on a pull request that upgrades a package with known advisories:

> ## 🧠 Dependency Intelligence Analysis
>
> **Overall Risk:** 🟠 **High**
> **Merge signal:** 👀 needs review
>   - log4net: known advisories (GHSA-2cwj-8chv-9pp9, GHSA-4f7c-pmjv-c25w)
>
> | Package | Change | Version | Risk |
> |---------|--------|---------|------|
> | [`log4net`](https://www.nuget.org/packages/log4net/2.0.9) | ⬆️ Upgraded | 2.0.8 → 2.0.9 | 🟠 High |
>
> ### 🔧 Security fixes
> - `log4net` 2.0.9: GHSA-2cwj-8chv-9pp9, GHSA-4f7c-pmjv-c25w. **Upgrade to 3.3.0 or later.**
>
> ### ⚠️ Risk Factors
> - Risk level raised to at least High because of known vulnerabilities in 2.0.9

## Quick start (under 5 minutes)

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) (the projects target `net10.0`). Git is needed for pipeline mode.

```bash
git clone https://github.com/lcmangalagiri/DependencyIntelligence.git && cd DependencyIntelligence

# Analyze the sample diff in samples/diffs (queries OSV.dev, so it needs internet access)
dotnet run --project src/DependencyIntelligence.PrAgent -- samples/diffs
```

You will see each change in the sample diff (an upgrade and a new package) with a risk level, and the exit code reflects the result. Add `--json` for machine-readable output, or `--repo <dir>` to scan a checked-out repository so changes are scored against what it currently uses.

To start the API with demo data and Swagger UI:

```bash
cd src/DependencyIntelligence.Api
dotnet run          # uses the "http" launch profile (Development) -> http://localhost:5135/swagger
```

## Use it on pull requests

### GitHub Actions

```yaml
name: Dependency Intelligence
on: pull_request

permissions:
  contents: read
  pull-requests: write   # lets the action post and update its comment

jobs:
  analyze:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0          # the base branch must be available to diff against
      - uses: lcmangalagiri/DependencyIntelligence@v0
        with:
          block-on-critical: true # fail the job on Critical risk
```

On each pull request that touches a dependency file the action:

1. Reads the dependency files that changed, comparing each manifest and lockfile as a whole file on the base branch and in the pull request, and extracts added, removed and upgraded packages (including transitive ones from lockfiles).
2. Scans the base branch to build the graph, so each upgrade is scored from the version actually in use.
3. Looks up known vulnerabilities for the new versions in OSV, works out the version that clears them, and compares the public API of NuGet and Maven upgrades.
4. Posts (and updates in place on later pushes) a PR comment, writes the job summary, adds a `dependency-risk: ...` label, and sets the outputs `risk-level`, `merge-signal`, `change-count` and `should-block`.

Pull requests from forks get a read-only token, so the comment and label cannot be posted; the job summary still contains the report.

The action's inputs (all optional):

| Input | Default | Purpose |
|---|---|---|
| `block-on-critical` | `false` | Fail the job when the overall risk is Critical |
| `post-comment` | `true` | Post the report as a PR comment (the job summary and outputs are always produced) |
| `apply-labels` | `true` | Add the `dependency-risk: ...` label |
| `api-diff` | `true` | Compare the public API of NuGet and Maven upgrades by downloading both package versions |
| `config` | repository root `.dependency-intelligence.json` | Path to a [policy file](#policy-file) |
| `graph-snapshot` | none | An org-wide graph (see [Org-wide graph](#org-wide-graph)) for blast radius across repositories |
| `github-token` | `github.token` | Token used to post the comment and label |

### Works with Dependabot and Renovate

Run the action on the pull requests those bots open, and let the merge signal decide what can merge without a human. This workflow enables auto-merge only for Dependabot PRs the analysis calls `low-risk`; everything else stays for review:

```yaml
name: Triage dependency updates
on: pull_request

permissions:
  contents: write
  pull-requests: write

jobs:
  triage:
    if: github.actor == 'dependabot[bot]'     # for Renovate use 'renovate[bot]'
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0
      - id: risk
        uses: lcmangalagiri/DependencyIntelligence@v0
      - name: Enable auto-merge for low-risk updates
        if: steps.risk.outputs.merge-signal == 'low-risk'
        run: gh pr merge --auto --squash "$PR_URL"
        env:
          PR_URL: ${{ github.event.pull_request.html_url }}
          GH_TOKEN: ${{ secrets.GITHUB_TOKEN }}
```

`gh pr merge --auto` only merges once your branch protection's required checks pass, so tests still gate the merge. The merge signal is an input to your rules, not a guarantee that a change is safe. A `low-risk` signal is deliberately hard to earn: the change must be within the policy limit and must not be a new direct dependency, a downgrade, a major version bump, a change that removed public API members, a package with known advisories, or one whose security data is unavailable.

You can also filter or require reviews by label: the action keeps exactly one label per PR, `dependency-risk: low`, `medium`, `high` or `critical`.

The action's outputs:

| Output | Values |
|---|---|
| `merge-signal` | `low-risk`, `needs-review`, `blocked`, `none` (no dependency changes) |
| `risk-level` | `Low`, `Medium`, `High`, `Critical` |
| `change-count` | number of dependency changes analyzed |
| `should-block` | `true` when the overall risk is Critical |

### Policy file

Optionally add `.dependency-intelligence.json` to the repository root (or pass `--config` / the action's `config` input). A copy with every option at its default is in [samples/dependency-intelligence.json](samples/dependency-intelligence.json):

```json
{
  "riskEngine": {
    "breakingChangeWeight": 0.3,
    "securityWeight": 0.4,
    "stabilityWeight": 0.1,
    "complexityWeight": 0.1,
    "blastRadiusWeight": 0.1
  },
  "autoMerge": { "maxRisk": "Low" },
  "apiDiff": { "enabled": true, "maxPackages": 25 },
  "labels": { "apply": true }
}
```

- **`riskEngine`**: relative weights of the five score components. Only the proportions matter (they are normalized), and anything you leave out keeps its default. Use this to match your team's risk appetite, for example by weighting security more for an internet-facing service. The API reads the same weights from `DependencyIntelligence:RiskEngine` in `appsettings.json`.
- **`autoMerge.maxRisk`**: the highest overall level that can still produce a `low-risk` signal. Raising it to `Medium` does not relax the other rules (new direct dependency, major bump, removed public API, advisories, unavailable data).
- **`labels.apply`**: set to `false` to stop adding labels.
- **`apiDiff`**: compare the public API of NuGet and Maven upgrades (see [Public API comparison](#public-api-comparison-nuget-and-maven)). `enabled` turns it off, and `maxPackages` caps how many package pairs are downloaded per run (the rest use version signals only). The action also has an `api-diff` input.

A malformed file stops the run with an error naming the file, so mistakes are not silently ignored.

### Org-wide graph

By default the agent only knows the repository it is scanning, so blast radius is "this repo". To see how many repositories an upgrade touches, build a snapshot from several checked-out repositories and give it to the agent:

```bash
dep-intel-pr-agent scan ../repo-a ../repo-b ../repo-c --export-snapshot org-graph.json
dep-intel-pr-agent --graph-snapshot org-graph.json        # or the action's graph-snapshot input
```

`scan` adds to an existing snapshot, so you can run it per repository on a schedule. The API's `/api/graph/snapshot` produces the same format.

### Azure Pipelines

Use the template in `pipelines/pr-agent-task.yml` (see the header of that file for the `resources:` snippet). Its parameters are `blockOnHighRisk` (fail the build on Critical risk), `postComment` (post the PR thread and status) and `dotnetVersion`. It reads the standard Azure DevOps variables (`SYSTEM_COLLECTIONURI`, `SYSTEM_TEAMPROJECT`, `BUILD_REPOSITORY_ID`, `SYSTEM_PULLREQUEST_PULLREQUESTID`, `SYSTEM_ACCESSTOKEN`, `SYSTEM_PULLREQUEST_TARGETBRANCH`) and sets `DepIntel.RiskLevel`, `DepIntel.MergeSignal`, `DepIntel.ChangeCount` and `DepIntel.ShouldBlock`. Labels are GitHub-only. The template has not been run on a live Azure DevOps organization yet, so expect to adjust it.

### As a .NET tool

```bash
dotnet pack src/DependencyIntelligence.PrAgent -c Release -o ./nupkg
dotnet tool install --global --add-source ./nupkg DependencyIntelligence.PrAgent
dep-intel-pr-agent ./path-to-diffs --json
```

Command line options:

| Option | Meaning |
|---|---|
| `<diff-dir>` | Local mode: read `*.diff` files from a directory instead of asking git |
| `--json` | Print the report as JSON |
| `--block-on-high-risk` | Exit with code 1 when the overall risk is Critical |
| `--repo <dir>` | Scan this directory to build the graph (local mode) |
| `--graph-snapshot <file>` | Load an org-wide graph |
| `--config <file>` | Policy file (default: `.dependency-intelligence.json`) |
| `scan <dir>... --export-snapshot <file>` | Build an org-wide graph from several checked-out repositories |

Environment variables (the action and the Azure template set these from their inputs): `DEPINTEL_POST_COMMENT`, `DEPINTEL_APPLY_LABELS`, `DEPINTEL_API_DIFF` (each `false` turns the feature off) and `DEPINTEL_GRAPH_SNAPSHOT`.

## What is covered

| Ecosystem | Manifests (direct dependencies) | Lockfiles (all resolved packages) | Vulnerability data | Public API comparison |
|-----------|---------------------------------|-----------------------------------|--------------------|-----------------------|
| NuGet | `*.csproj`, `*.vbproj`, `*.fsproj`, `Directory.Packages.props`, `Directory.Build.props`, `packages.config` (`*.vcxproj` from its diff) | `packages.lock.json` | OSV (NuGet) | Yes |
| npm | `package.json` | `package-lock.json` (v1, v2, v3), `yarn.lock` (v1 and Berry), `pnpm-lock.yaml` | OSV (npm) | No |
| Maven | `pom.xml` (properties resolved from the file itself) | none | OSV (Maven) | Yes |
| Python | `requirements.txt` | `poetry.lock`, `Pipfile.lock` | OSV (PyPI) | No |
| Go | `go.mod` | `go.sum` | OSV (Go) | No |
| Rust | `Cargo.toml` (from its diff) | `Cargo.lock` | OSV (crates.io) | No |
| C/C++ | `vcpkg.json`, `conanfile.txt`, `conanfile.py`, `CMakeLists.txt` (from their diffs) | none | **None.** OSV has no package-level data for these, so the report says "security risk not assessed" rather than implying the package is clean | No |

Manifests are parsed as whole files before and after the change (not guessed from diff lines), so single-line files, reformatting and multi-line elements come out right. Versions that cannot be known from the file alone, such as an MSBuild or Maven property that is not defined in it, or `file:`, `git+` and `workspace:` specifiers, are skipped rather than guessed. `Cargo.toml`, C/C++ manifests and `*.vcxproj` still use diff-based parsing. Locally, when you pass `.diff` files, every manifest falls back to its diff.

Not yet supported: other lockfile formats (`Gemfile.lock`, `composer.lock`, and similar) and ecosystems beyond those above.

Things to be aware of:

- **Unknown is not safe.** If OSV cannot be reached, returns an error, or the version is an open range (`>=1 <2`, `1.x`, `*`), the package gets a neutral score and a risk factor saying security was not assessed. Caret and tilde versions (`^18.2.0`) are reduced to their base version for the lookup.
- **Serious advisories set a minimum risk level.** Security is one weighted part of the overall score, so on its own it could be averaged away. A target version with a Critical or High advisory is rated at least High; an advisory of unknown severity is rated at least Medium. The report lists "Risk level raised to at least ..." as a risk factor when this applies. `--block-on-high-risk` still blocks only on Critical overall.
- **Breaking-change prediction is a heuristic, with one source of real evidence.** By default it flags major-version increases, which is a convention authors do not always follow. For NuGet and Maven upgrades it can also compare the public API of the two versions ([details below](#public-api-comparison-nuget-and-maven)). Neither has been validated against a labeled dataset yet. See [benchmarks](#benchmarking-the-risk-scoring).
- **Lockfiles are compared as whole files, in git mode only.** The agent reads the lockfile on the target branch and in the pull request and reports every resolved package that was added, removed or moved, including transitive ones (shown as "(transitive)"). When a lockfile and a manifest describe the same package, the lockfile's exact version is used. A malformed lockfile is listed under "Not analyzed" instead of being skipped silently. A new transitive dependency with no findings does not by itself force a review; a new direct dependency does. The comment shows the 40 highest-risk rows and counts the rest (the job summary lists everything) to stay under GitHub's comment size limit.
- **Some numbers are heuristics, and the tool does not invent others.** The overall score is a weighted sum of five components you can tune in the [policy file](#policy-file). The blast-radius component saturates at 50 affected repositories. Signals the tool has no data for (for example package age in a fresh scan) add nothing to the score instead of a made-up constant, and the tool does not estimate effort or time.

## Public API comparison (NuGet and Maven)

Version numbers are a promise, not evidence. For NuGet and Maven upgrades the agent downloads both versions of the package (from nuget.org or Maven Central), reads the public API out of the compiled code, and reports what changed. Assemblies and class files are only parsed, never loaded or run.

- A **major bump that removed or changed nothing** is rated lower and says so ("no public API members were removed or changed").
- A **patch or minor release that removed or changed a public member** is rated as breaking, which catches semantic-versioning violations. The comment lists examples such as `type Ns.Gone` or `Ns.Tools.Do(String)`.
- A major bump **still needs a human review** for the merge signal, because behavior can change without any signature changing.

You can try it on any package (NuGet ids, or `group:artifact` for Maven):

```bash
dotnet run --project tools/DependencyIntelligence.Benchmark -- compare Newtonsoft.Json 12.0.3 13.0.1
# Newtonsoft.Json 12.0.3 -> 13.0.1 (netstandard2.0): 0 removed or changed, 10 added
dotnet run --project tools/DependencyIntelligence.Benchmark -- compare junit:junit 4.12 4.13.2
# junit:junit 4.12 -> 4.13.2 (jar): 0 removed or changed, 99 added
```

What it compares: public and protected types (including nested ones), their kind, the types they inherit from, and their methods, constructors, properties, fields and events, with parameter and return types. NuGet comparison prefers `ref/` assemblies (exactly the public API) over `lib/` and uses the newest target framework both versions share. Maven comparison reads the JAR's class files using the JVM's erased descriptors, so generic type arguments are not compared, and ignores synthetic and bridge members, anonymous classes and packages named `internal`.

Two refactorings that do not break callers are not reported as removals: a member that moved up to a parent class in the same package, and an interface a class now inherits through a parent instead of declaring directly.

What it cannot see: behavior changes, attributes, default values, generic constraints, making a class sealed, or adding members to an interface (which breaks implementers). It does nothing for packages without compiled code, for versions that share no target framework, or when the registry is unreachable, and then the version-based signal applies. It downloads at most `apiDiff.maxPackages` (default 25) package pairs per run, once each, and NuGet and Maven share that budget. Set `apiDiff.enabled` to `false` to turn it off. npm (TypeScript declarations) and Rust crates are not supported yet.

## Benchmarking the risk scoring

The breaking-change prediction is a heuristic (it flags major-version increases), and it has not been validated. Two tools exist to change that:

```bash
# 1. Mine labeled upgrades from Dependabot and Renovate pull requests (labels come from CI results; see the caveats in benchmarks/README.md)
dotnet run --project tools/DependencyIntelligence.DatasetBuilder -- --repos owner/repo-a owner/repo-b --out my-dataset.jsonl --token $GITHUB_TOKEN

# 2. Measure the predictor against it, next to trivial "always" and "never" baselines
#    (--api-diff also judges the public API comparison on the NuGet and Maven rows, side by side with the version heuristic)
dotnet run --project tools/DependencyIntelligence.Benchmark -- my-dataset.jsonl --misses --api-diff
```

The repository ships the tools and the dataset format, **not a validated dataset**: `benchmarks/datasets/format-example.jsonl` contains placeholder rows only. Collecting a large, diverse, reviewed dataset and publishing the measured results is open work. See [benchmarks/README.md](benchmarks/README.md) for how the labels work and where they are unreliable.

## Architecture

```mermaid
graph TD
    API[REST API<br/>ASP.NET Core 10] --> KG[Knowledge Graph]
    API --> RE[Risk Engine]
    API --> RO[Rollout Planner]
    API --> MCP[MCP Server]
    API --> SK[Semantic Kernel Plugin]

    PRA[PR Agent<br/>GitHub Action / Azure Pipelines / CLI] --> KG
    PRA --> RE

    MCP --> KG
    MCP --> RE
    MCP --> RO

    SK --> KG
    SK --> RE
    SK --> RO

    RE --> OSV[OSV.dev API]
    RE --> REG[nuget.org / Maven Central<br/>public API comparison]
    RE --> KG

    RO --> KG
    RO --> RE
```

### Projects

| Project | Role |
|---------|------|
| **DependencyIntelligence.Core** | Interfaces (`IKnowledgeGraphService`, `IRiskEngineService`, `IRolloutService`, `IVulnerabilityService`, `IApiSurfaceComparer`, `IRiskHistoryStore`, `IWaveCheck`) and domain models |
| **DependencyIntelligence.KnowledgeGraph** | In-memory dependency graph with transitive closure, reverse-adjacency indexing, duplicate detection and JSON snapshots |
| **DependencyIntelligence.RiskEngine** | Risk scoring from OSV.dev data, version signals and public API comparison (NuGet, Maven), blast radius, risk history, and the breaking-change benchmark |
| **DependencyIntelligence.Rollout** | Wave-based rollout planning (Sequential, Parallel, Canary, RiskBased) with pluggable validation checks (experimental) |
| **DependencyIntelligence.PrAgent** | The PR agent and CLI: manifest and lockfile parsing, repository scanning, merge signal, GitHub and Azure DevOps reporting |
| **DependencyIntelligence.McpServer** | Model Context Protocol server and tools for AI agent integration, hosted by the API (experimental) |
| **DependencyIntelligence.SemanticKernel** | Semantic Kernel plugin exposing the analysis as LLM-callable functions, with no AI model connector (experimental) |
| **DependencyIntelligence.Api** | ASP.NET Core 10 Minimal API exposing the engine over REST (experimental) |
| **DependencyIntelligence.Benchmark** (`tools/`) | Measures breaking-change prediction against a labeled dataset, and compares the public API of two package versions |
| **DependencyIntelligence.DatasetBuilder** (`tools/`) | Mines labeled upgrades from Dependabot and Renovate pull requests and their CI results |
| **DependencyIntelligence.Tests** | xUnit + FluentAssertions test suite |

## Experimental components

The PR agent above is the core of this project and the part with the most testing. The components below are earlier-stage: they share the same risk engine, but their state lives in memory, they have no real users yet, and they may change. They are optional.

### How they behave

### Knowledge graph and persistence

The graph lives in memory and is saved as a JSON snapshot so it survives restarts. The API loads `DependencyIntelligence:GraphStoragePath` (default `data/knowledge-graph.json`) at startup, saves it every 30 seconds when it changed, and saves once more on shutdown. Set the path to empty to run purely in memory. For multiple API instances, back `IKnowledgeGraphService` with a graph database instead.

Demo data is opt-in: `DependencyIntelligence:SeedDemoData` is `true` in `appsettings.Development.json` and only applies to an empty graph. Real data comes from `POST /api/graph/ingest`: send the repository, and describe its packages in `nodes` (id, name, version, ecosystem). Packages listed only by ID still link the repository to them (`affected-repos`), but cannot be searched or scored; the response lists them in `packagesWithoutDetails`. Sending a package again replaces its stored details. The PR agent does not need a pre-populated graph: it scans the target branch itself.

### Public API comparison

The API compares the public API of the current and target versions of NuGet and Maven packages, as the PR agent does. This downloads both packages from nuget.org or Maven Central the first time an upgrade is scored; if that fails or takes longer than 30 seconds, the score uses version signals only. Set `DependencyIntelligence:ApiDiffEnabled` to `false` to turn it off.

### Risk history

Every score the engine computes is recorded and available from `GET /api/risk/{nodeId}/history`. History is kept in memory (100 scores per package); implement `IRiskHistoryStore` over a database to retain it longer.

### Rollout wave validation

`POST /api/rollout/plans/{planId}/waves/{waveOrder}/validate` runs these checks and returns an aggregate result, with the individual results stored on the wave:

| Check | Fails when |
|-------|-----------|
| Wave sequence | The wave is not the active (or a completed) wave, or earlier waves are unfinished |
| Wave scope | The wave is empty, or repositories in it no longer consume the dependency according to the graph |
| Risk gate | Re-scoring the upgrade shows higher risk than when the plan was created |

Register your own `IWaveCheck` implementations (CI status, health probes) and pass them to `RolloutService` to replace the built-in set. Validation does not block `advance`; callers decide whether to require a passing result first.

## Experimental: AI agent surfaces

### MCP tools

The API is an MCP server at `/mcp` (Streamable HTTP transport), so standard MCP clients can connect to it directly.

#### Connect a client

Start the API. In development it loads demo data when its graph is empty:

```bash
dotnet run --project src/DependencyIntelligence.Api --launch-profile http
```

**Claude Code**

```bash
claude mcp add --transport http dependency-intelligence http://localhost:5135/mcp
```

**VS Code** (`.vscode/mcp.json`)

```json
{
  "servers": {
    "dependency-intelligence": { "type": "http", "url": "http://localhost:5135/mcp" }
  }
}
```

Other clients need the same URL and the Streamable HTTP transport. Clients that only start local commands (stdio) are not supported directly.

Then ask, for example: *"How risky is it to upgrade Serilog to 4.0.0, and why?"* To see the protocol without a client, run the MCP requests in `src/DependencyIntelligence.Api/DependencyIntelligence.Api.http`.

> **The server has no authentication.** Anyone who can reach it can read the graph and create rollout plans, so keep it on localhost or put it behind a gateway that authenticates callers. Browser requests to `/mcp` are accepted only from localhost pages; add other origins to `DependencyIntelligence:McpAllowedOrigins`.

#### Tools

| Tool | Description |
|------|-------------|
| `dependency_risk_check` | Risk score and level with the reasoning: risk factors, component risks and their weights, advisories, public API comparison |
| `dependency_risk_history` | Earlier risk scores for a package, newest first |
| `dependency_impact` | Affected repos, teams and pipelines, plus the risk score |
| `dependency_search` | Search the org-wide knowledge graph |
| `rollout_plan_create` | Generate a rollout plan |
| `rollout_status` | View active rollout plans |
| `detect_duplicates` | Find packages used at several versions |
| `complexity_analysis` | Repository dependency complexity metrics |

Tools that take a `packageId` accept a package name (`Newtonsoft.Json`) or the exact node ID from `dependency_search`. A package that is not in the graph, or a name that matches several versions, returns an error instead of a score.

All tools are marked read-only except `rollout_plan_create`, which stores a plan. Scripts that do not speak MCP can run the same tools over plain HTTP with `/mcp/tools/{toolName}/execute`, as below.

#### Example: the reasoning behind a score

With the demo data loaded, an agent can ask how risky it is to move Newtonsoft.Json from 13.0.3 to 14.0.0:

```bash
curl -X POST http://localhost:5135/mcp/tools/dependency_risk_check/execute \
  -H "Content-Type: application/json" \
  -d '{"packageId": "Newtonsoft.Json", "targetVersion": "14.0.0"}'
```

The result's `content` is a JSON string. Decoded and shortened:

```json
{
  "OverallScore": 0.352,
  "Level": "Medium",
  "BreakingChangeRisk": 0.9,
  "SecurityRisk": 0.05,
  "StabilityRisk": 0.3,
  "ComplexityRisk": 0.1,
  "BlastRadius": 0.06,
  "Weights": { "BreakingChange": 0.3, "Security": 0.2, "Stability": 0.15, "Complexity": 0.15, "BlastRadius": 0.2 },
  "RiskFactors": ["Major version bump detected"],
  "AdvisoryIds": [],
  "SuggestedMinimumVersion": null,
  "ApiBreaking": null
}
```

- The overall score is the sum of each component times its weight: `0.9 × 0.3 + 0.05 × 0.2 + 0.3 × 0.15 + 0.1 × 0.15 + 0.06 × 0.2 = 0.352`. Serious known vulnerabilities can raise it to a minimum level; `RiskFactors` says when that happened.
- `RiskFactors` lists the main reasons in plain language. It does not explain every component: here nothing states why stability is 0.3.
- `ApiBreaking` is `null` because the public APIs could not be compared.

### Semantic Kernel plugin

Functions callable by LLMs via Semantic Kernel (the plugin needs no AI model connector; the host application brings the model): `analyze_upgrade_risk`, `get_impact_analysis`, `create_rollout_plan`, `advance_rollout`, `detect_duplicates`, `analyze_complexity`, `search_dependencies`. They find packages the same way as the MCP tools. Every MCP result carries a notice and every plugin output ends with the disclaimer.

## Experimental: REST API

Enum values such as risk levels and rollout strategies are returned as names (`"Medium"`, `"RiskBased"`). Requests accept names or numbers. `src/DependencyIntelligence.Api/DependencyIntelligence.Api.http` has runnable examples of the main endpoints.

### Knowledge graph

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/graph/nodes/{nodeId}` | Get dependency node |
| GET | `/api/graph/search?query=&ecosystem=` | Search packages |
| GET | `/api/graph/nodes/{nodeId}/dependencies?includeTransitive=` | Get dependencies |
| GET | `/api/graph/nodes/{nodeId}/dependents?includeTransitive=` | Get reverse dependencies |
| GET | `/api/graph/nodes/{nodeId}/transitive?maxDepth=` | Transitive closure |
| GET | `/api/graph/nodes/{nodeId}/affected-repos` | Affected repositories |
| GET | `/api/graph/duplicates?organization=` | Detect duplicates |
| GET | `/api/graph/complexity/{repositoryId}` | Complexity analysis |
| GET | `/api/graph/snapshot` | Export the whole graph (input for the PR agent's `--graph-snapshot`) |
| POST | `/api/graph/ingest` | Ingest a repository, its packages and their dependencies |

### Risk engine

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/risk/{nodeId}?targetVersion=` | Compute upgrade risk |
| GET | `/api/risk/{nodeId}/history?count=` | Recent risk scores, newest first |
| GET | `/api/risk/{nodeId}/impact?fromVersion=&toVersion=` | Impact analysis |
| GET | `/api/risk/{nodeId}/breaking-change?fromVersion=&toVersion=` | Breaking change prediction (major-version heuristic) |

The risk, history and impact endpoints and `POST /api/rollout/plans` accept a node ID or a package name, and return 404 with an explanation when the package is not in the graph or the name matches several versions. Encode a slash in an ID as `%2F` (`npm:@types%2Fnode@18.0.0`).

### Rollout planning

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/rollout/plans` | Create rollout plan |
| GET | `/api/rollout/plans/{planId}` | Get plan |
| GET | `/api/rollout/plans/active` | List active plans |
| POST | `/api/rollout/plans/{planId}/advance` | Advance to next wave |
| POST | `/api/rollout/plans/{planId}/rollback` | Rollback wave |
| POST | `/api/rollout/plans/{planId}/waves/{waveOrder}/validate` | Validate wave |

### MCP protocol

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/mcp` | MCP server (Streamable HTTP) for MCP clients |
| GET | `/mcp/tools` | List the tools over plain HTTP |
| POST | `/mcp/tools/{toolName}/execute` | Run a tool over plain HTTP |

## Development

```bash
dotnet build DependencyIntelligence.slnx
dotnet test DependencyIntelligence.slnx

# after changing package references, regenerate the third-party license list
pwsh scripts/update-third-party-notices.ps1
```

The tests do not need network access. Repository layout: `src/` holds the libraries, the PR agent and the experimental API, `tools/` the benchmark and dataset builder, `tests/` the test suite, `samples/` example inputs, `benchmarks/` the dataset format and notes, and `pipelines/` the Azure DevOps template.

See [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md).

## License

Licensed under the [Apache License, Version 2.0](LICENSE). Redistributions and derivative works must keep the attribution in [NOTICE](NOTICE). The open-source packages this project depends on, and their licenses, are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

The software is provided "as is", without warranty of any kind, and the authors and contributors accept no liability for its use, to the maximum extent the law allows. Risk scores, vulnerability findings and rollout plans are automated decision support and can be wrong or incomplete. Read [DISCLAIMER.md](DISCLAIMER.md) before relying on it; the same notice appears in every PR comment, the console report and the API docs.

"Dependency Intelligence" and "dep-intel-pr-agent" are names of this project and are not licensed for use as the name of a derivative or a competing product (Section 6 of the License).

Other product and company names mentioned here (including Dependabot, Renovate, GitHub, Azure DevOps and OSV.dev) belong to their respective owners. They are named only to describe how this project works with them. This project is not affiliated with, sponsored by or endorsed by them.

## Key domain models

- **DependencyNode**: package/component in the knowledge graph (name, version, ecosystem, owner, consumer count)
- **DependencyEdge**: directional relationship between nodes (direct, transitive, dev-only, peer, optional, build-tool)
- **RiskScore**: multi-dimensional risk (breaking change, security, stability, complexity, blast radius)
- **ImpactAnalysis**: blast radius showing affected repos, teams, and pipelines
- **RolloutPlan**: wave-based deployment strategy with validation gates
- **RepositoryInfo**: repository metadata with dependency associations
