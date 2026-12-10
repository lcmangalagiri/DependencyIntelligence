# Breaking-change benchmark

Measures how often the risk engine's breaking-change prediction agrees with what actually happened when a
package was upgraded.

```bash
dotnet run --project tools/DependencyIntelligence.Benchmark -- benchmarks/datasets/<your-dataset>.jsonl --misses
```

The tool prints precision, recall, F1 and accuracy overall and per ecosystem, and lists every false
positive and false negative so you can see where the heuristic fails.

## What is being measured

Two predictors can be judged against labeled upgrades:

- **The version heuristic**: `PredictBreakingChangeAsync` flags an upgrade as breaking when the **major version
  increases**. That is a semver heuristic, not a learned model. The benchmark exists to quantify how good (or bad)
  it is on real data, and to give any future model something to beat.
- **The public API comparison** (`--api-diff`, NuGet and Maven rows): flags an upgrade as breaking when public API
  members were removed or changed. See the "Judging the public API comparison" section below.

Neither measures the security score, which comes straight from OSV advisories rather than from a prediction.

## Dataset format

One JSON object per line:

```json
{"ecosystem":"npm","package":"example","from":"1.4.2","to":"2.0.0","breaking":true,"source":"https://link-to-evidence"}
```

| Field | Meaning |
|-------|---------|
| `ecosystem` | `NuGet`, `npm`, `pip`, `Cargo`, ... (used for the per-ecosystem breakdown) |
| `package`, `from`, `to` | The upgrade |
| `breaking` | Ground truth: did the upgrade break consumers? |
| `source` | Evidence for the label: changelog entry, issue, failing CI run |

`datasets/format-example.jsonl` shows the shape only. **Its rows are placeholders, not real labels, and
must not be used to report results.**

## Building a dataset you can defend

A result is only as credible as its labels. Label from outcomes, not from the version number (that would
make the benchmark circular):

- **CI outcomes of automated update PRs.** For repositories that use Dependabot, an update PR
  whose build or tests fail is a `breaking` example; one that merges green is not. This gives labels at scale
  with a verifiable link per row.
- **Changelogs and release notes** that explicitly document breaking changes, including minor and patch
  releases that broke consumers anyway.
- **Hold out data.** Collect the dataset before tuning any heuristic, and keep a test split you do not tune on.
- **Report size and sources** alongside the numbers. The tool warns below 100 rows.

## Mining labels with the dataset builder

```bash
dotnet run --project tools/DependencyIntelligence.DatasetBuilder -- \
  --repos owner/repo-a owner/repo-b --out my-dataset.jsonl --token $GITHUB_TOKEN --max-rows 200 --max-prs 300
```

For each closed pull request opened by `dependabot[bot]` or `renovate[bot]`, the tool reads the package, the versions and the ecosystem
from the PR title and branch name (`Bump x from 1.2.3 to 1.3.0`, `dependabot/npm_and_yarn/...`), then looks at the CI
check runs of **the bot's first commit**, and writes one row:

| CI result on the bot's commit | Label |
|-------------------------------|-------|
| At least one check failed | `breaking: true` |
| At least one check ran and all passed (or were skipped) | `breaking: false` |
| No checks, cancelled or still running | no row |

Each row keeps its evidence: the pull request URL (`source`), the CI conclusion and how many checks were considered.
Rows are appended to the output file, so you can run it over many repositories and review the result.

The first commit is used on purpose. If a person later pushes a fix to the same branch and the PR merges green,
the later state would hide that the upgrade broke the build.

### Where these labels are unreliable

Read results with these in mind, and say so when you publish them:

- **A failing check is not always a breaking change.** Flaky tests, infrastructure outages and checks unrelated to the
  dependency all fail builds. The tool ignores checks whose names contain `codeql`, `dependabot`, `license`, `label`,
  `stale` or `cla`, but it cannot tell the rest apart. Expect noise in the `breaking` class.
- **A passing build is not proof of compatibility.** Behavior changes that tests do not cover will not show up.
- **Selection bias.** Repositories that use Dependabot and have CI are not typical, and popular packages dominate.
- **Only single-package updates are parsed.** Dependabot titles (`Bump x from 1 to 2`) and Renovate titles (`Update dependency x to v2`, with the old version taken from the PR body) are read. Grouped updates, GitHub Actions and Docker updates are skipped, and a
  Renovate PR is skipped if its body has no change table or its files span several ecosystems.
- **Rate limits.** Without a token GitHub allows 60 requests per hour (three per pull request). Use a token for anything
  beyond a smoke test.

### Reading the benchmark output

The benchmark prints precision, recall, F1 and accuracy for the predictor, overall and per ecosystem, followed by two
trivial baselines, "always breaking" and "never breaking". Breaking upgrades are usually the minority, so a predictor
can look accurate while adding nothing: compare it with the baselines and look at recall and precision on the
`breaking` class, not accuracy alone.

### Judging the public API comparison

With `--api-diff` the benchmark also runs the NuGet public API comparison on the dataset and prints it next to the version
heuristic, **on exactly the rows the comparison could handle** (other ecosystems and packages without a managed
assembly are excluded from both sides). Three rows are shown: the version heuristic, the API comparison, and "either
signal". If the API comparison does not beat the version heuristic on recall or precision for the `breaking` class, it
is not adding evidence for that dataset, and that is a valid result to publish.

Keep in mind when reading it:

- The labels (see above) are noisy, and a failing build can have causes unrelated to the API. A removed member with a green
  build is not necessarily a false positive: the removed member may not be used by that repository.
- The comparison needs both package versions on nuget.org, so private or unlisted packages are not covered.
