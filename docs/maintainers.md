# Maintainer notes

Operational facts for people who cut releases and keep CI green. Consumers
should not need anything here; the root `README.md` and the area READMEs are
the public documentation.

## Repository layout

| Folder | Contents |
|---|---|
| `foundation/` | Hosting core, SQLite packages, the native build (`native/`), the sample app (`samples/`), CI helper scripts (`tools/ci-checks/`), the icon renderer (`tools/icon/`) |
| `embeddings/` | ONNX hosting, embeddings, the vector store, the trim-smoke tool |
| `ingestion/` | Ingestion core and its four satellites |
| `chat/` | Chat over ONNX Runtime GenAI and the RAG recipe |
| `benchmarks/` | The BenchmarkDotNet suite (`Qavren.Edge.Benchmarks`), run by `benchmarks.yml` and by hand; results page `docs/site/benchmarks.md` |
| `docs/` | Design specs and implementation plans under `superpowers/`, the docs site under `site/`, and this file |
| `.github/` | `ci.yml` (every PR and every merge-queue group), `native.yml` (called by ci and release), `release.yml` (tags), `tier0-genai-smoke.yml` (manual), `benchmarks.yml` (manual), `docs.yml` (every PR, deploys on `main`), `upstream-pins.yml`, branch protection JSON, merge queue ruleset JSON |

Each area folder has a `Directory.Build.props` that appends its package tags;
the root `Directory.Build.targets` packs the icon and each package's README
and composes the tags. Error-code ranges are allocated per area and listed in
`foundation/docs/errors.md`.

## GitHub and nuget.org

- Organisation `qavren-oss`, repository `qavren-oss/qavren-edge`. The bare name
  `qavren` on GitHub is an unrelated user account; never use it in a remote
  URL, a workflow, or a tool argument.
- Branch protection on `main`: required contexts `ci-gate` and
  `natives / native-gate`, strict, linear history, conversation resolution.
  The JSON is `.github/branch-protection.json` and `assert-workflows.py` checks
  that the contexts still match the gate jobs.
- `main` merges through a **merge queue**, a repository ruleset whose JSON is
  `.github/merge-queue-ruleset.json` (squash, up to three groups building at
  once, a 120-minute check timeout). See "Merging" below.
- The nuget.org owner is the `Qavren` organisation (admin `stevenfackley`).
  The `Qavren.` package-ID prefix is reserved to it (requested 2026-09-10,
  confirmed by nuget.org support 2026-09-11).
- Publishing uses nuget.org **Trusted Publishing**, not an API key: a policy on
  the `Qavren` owner trusts GitHub Actions from `qavren-oss/qavren-edge`,
  workflow `release.yml`, glob `Qavren.*`. `release.yml` requests
  `id-token: write` and `NuGet/login@v1` exchanges the OIDC token for a
  one-hour key at publish time. There is no `NUGET_API_KEY` secret and there
  must not be one.

## Merging

`gh pr merge <n> --squash` (or "Merge when ready" on the pull request) does not
merge: it puts the pull request in the queue. The queue builds it on a
temporary `gh-readonly-queue/main/...` branch, on top of `main` plus everything
queued ahead of it, runs `ci.yml` there through the `merge_group` trigger, and
squashes it onto `main` when `ci-gate` and `natives / native-gate` are green on
that branch. A pull request that fails there is dropped from the queue and the
ones behind it are rebuilt without it.

What that buys: several green pull requests land in about one CI cycle. Before
the queue, strict "up to date" protection meant every merge put every other
pull request behind, so ten pull requests were ten serial rebases and ten
serial CI runs (seven hours on 2026-11-11).

- The pull request's own CI must be green before it can be queued; the queue
  then runs CI again on the combined result. Nothing needs rebasing by hand.
- The four device lanes do not run in the queue (`if: github.event_name !=
  'merge_group'`; `ci-gate` passes a skipped lane). They run on the pull
  request and again on the push to `main`. The iOS lane alone is about 30
  minutes on a hosted macOS runner, and running it in the queue as well
  doubled the time to merge. The cost: a device-only break that appears only
  when two pull requests combine shows up on `main`, not in the queue.
- `test (macos-15)` does not run in the queue either, for the same reason and
  at the same cost. The Apple native leg runs on Linux when its exact cache
  entry exists, because it then only restores files. So the queue needs a
  hosted macOS runner only for a change under `foundation/native/` or to
  `native.yml`. Hosted macOS runners can be unavailable for 15 minutes, which
  cancels the job and drops the pull request.
- A maintainer's own pull request (author listed in the `test` matrix of
  `ci.yml`, branch inside this repo) does not run `test (macos-15)`. The
  maintainer's Mac runs the same steps and posts the commit status
  `macos (mini)`. That status is not a required check, so look at it before
  you queue: no status means no macOS test until the push to `main`. The Mac
  polls from outside. This repo has no self-hosted runner and must not get one,
  because it is public. Forks and Dependabot keep the hosted job.
- Repository admins can bypass the queue (`gh pr merge <n> --squash --admin`).
  That is for a jammed queue, not for skipping a red lane.
- The ruleset is not applied from the file automatically. After editing
  `.github/merge-queue-ruleset.json`, apply it:
  ```
  gh api repos/qavren-oss/qavren-edge/rulesets --jq '.[] | "\(.id) \(.name)"'
  gh api -X PUT repos/qavren-oss/qavren-edge/rulesets/<id> --input .github/merge-queue-ruleset.json
  ```
  (`-X POST repos/qavren-oss/qavren-edge/rulesets` creates it the first time.)
- `ci.yml` must keep its `merge_group` trigger. Without it the required checks
  never report on the queue's branch and every queued pull request times out;
  `assert-workflows.py` fails if the trigger or the ruleset file goes missing.

## Cutting a release

Versions are computed by MinVer from `v*` tags; there is no version in any
project file. A tag containing `-` (e.g. `v1.0.0-rc.1`) produces a prerelease
on nuget.org and a GitHub release marked prerelease; a bare `vX.Y.Z` tag
produces a stable release. `Qavren.Edge.Ingestion.DataIngestion` is the one
exception: its own suffix target (see its `.csproj`) keeps it on
`X.Y.Z-preview` even on a stable tag, because it references a prerelease-only
Microsoft package and NuGet's `NU5104` rule forbids a stable package
depending on a prerelease one — see "DataIngestion stays prerelease" below.

1. Everything to ship is on `main` and `ci-gate` is green. Then build and run an
   Android app from the packages of that CI run:
   `gh workflow run tier0-genai-smoke.yml --ref main -f packages_run_id=<run id>`.
   Only some GitHub hosts restore the wrong native libraries, so the result
   covers that case only when the summary names Azure as the host. Start it again
   until it does.
2. Dry run: `gh workflow run release.yml --ref main`. On `workflow_dispatch`
   the `pack` job builds the natives, packs, asserts the package metadata,
   zips, generates the SBOM and checksums, and uploads a `release-dry-run`
   artifact; the `publish` job does not start. This proves the workflow
   shape but never touches nuget.org.

   `release.yml` is split so that only `publish` can publish. `pack` restores
   and builds the solution and runs the SBOM action with `contents: read` and
   no `id-token`; it hands everything over as the `release-assets` artifact.
   `publish` runs only on a `v*` tag, builds nothing, checks every file in the
   artifact against the `SHA256SUMS.txt` that `pack` wrote, then holds the
   OIDC token for the push and `contents: write` for the GitHub release.
3. Rehearsal, required for a stable cut: tag `v1.0.0-rc.1` on `main` and push
   it.
   ```
   git tag -a v1.0.0-rc.1 <sha> -m "Qavren.Edge 1.0.0-rc.1"
   git push origin v1.0.0-rc.1
   ```
   `release.yml` runs for real — this is a genuine OIDC push of a prerelease,
   the only end-to-end proof of the publish path and of the DataIngestion
   suffix logic short of the stable tag itself. On a `-` tag the suffix target
   doesn't fire, so every package, `Qavren.Edge.Ingestion.DataIngestion`
   included, packs untouched as `1.0.0-rc.1`.
4. Verify the rehearsal before cutting the stable tag: all packages for that version listed
   on nuget.org, the GitHub release marked prerelease, and
   `dotnet add package Qavren.Edge --prerelease` resolving `1.0.0-rc.1` in a
   scratch project.
5. Tag `v1.0.0` on the same commit and push it:
   ```
   git tag -a v1.0.0 <sha> -m "Qavren.Edge 1.0.0"
   git push origin v1.0.0
   ```
   `release.yml` runs again, this time stable:
   `Qavren.Edge.Ingestion.DataIngestion` packs as `1.0.0-preview` (its suffix
   target fires because the tag carries no `-`), every other package as
   `1.0.0`.
6. Confirm the stable release: packages, symbol packages, native archives,
   SBOM and `SHA256SUMS.txt` all present, GitHub release not marked
   prerelease. Unlist the `1.0.0-rc.1` packages only if the rehearsal turned
   up something wrong with them; leaving them listed is fine. Give the exact
   `Qavren.Edge.Ingestion.DataIngestion` version in the release notes, because
   `--prerelease` picks `1.0.0-rc.1` over `1.0.0-preview`.

A published version cannot be replaced, only unlisted — this applies to the
rc packages too if step 6 finds a reason to pull them, and applies without
exception to `1.0.0` itself once it is out. If a tagged run fails before the
push, nothing is published: fix on `main`, delete and re-point the tag, push
it again. Re-running the failed job replays the workflow file at the tagged
commit, so it only helps when the fix is not in the workflow.

### DataIngestion stays prerelease

`ci.yml`'s Windows pack lane re-packs the whole solution under
`-p:MinVerVersionOverride=9.9.9` and runs
`assert-packages.ps1 -StableOverride 9.9.9` against it, on every PR, so a
stable release tag cannot reach `release.yml`'s pack step and fail `NU5104`
there — proven 2026-09-23: an unguarded `-p:MinVerVersionOverride=1.0.0` pack
of `Qavren.Edge.Ingestion.DataIngestion` alone fails `NU5104` (a stable
package must not depend on a prerelease one); with the suffix target it packs
`1.0.0-preview` instead, depending on `Qavren.Edge.Ingestion 1.0.0`.

### After 1.0

- `PackageValidationBaselineVersion` is `1.0.0` in the packable block of
  `Directory.Build.targets` (set right after the 2026-09-25 release), so every
  pack is checked for breaking changes against 1.0.0. A deliberate break needs
  a `CompatibilitySuppressions.xml` and a major version bump.
  `Qavren.Edge.Ingestion.DataIngestion` keeps validation off until it drops its
  prerelease suffix.
- ADR 0003 and chat ADR 0009 hold the ONNX Runtime / ONNX Runtime GenAI pin
  re-evaluations. A pin bump is a post-1.0 minor, proved by the tier-0 GenAI
  smoke plus the nightly model tests as the soak.

## CI shape

- `ci.yml` runs on every PR, on every merge-queue group and on `main`: host test lanes on Windows, Ubuntu
  and macOS; device lanes for Android (emulator), iOS (simulator), Mac
  Catalyst and Windows; a trim smoke; and the `natives` job that calls
  `native.yml`. `ci-gate` fans everything in; with `natives / native-gate` it is one of the two required contexts.
- `native.yml` builds the SQLite natives once per OS leg and caches them on a
  content key; a managed-only PR reuses the cache, and the `reuse` job repairs
  a missing cache entry from the last good run's artifact (it needs
  `actions: read` from every caller, `ci.yml` and `release.yml` both grant it).
- `model-tests` and `chat-model-tests` run nightly and on manual dispatch
  only, fetch a pinned model and verify its SHA-256 on every run; they never
  gate a PR.
- `benchmarks.yml` runs the benchmark suite on `workflow_dispatch` only (inputs
  `full` and `models`), on `ubuntu-24.04` and `macos-15` (arm64, NEON). Never on a PR or
  a schedule: it spends hosted minutes and two model downloads to measure whichever runner
  it drew, and a hosted-runner number cannot gate anything. It reuses `native.yml` and the
  model lanes' pinned, hash-verified, content-keyed model caches. Results land in the job
  summary and in the `benchmarks-<os>` artifact (`artifacts/benchmarks/`); the published
  numbers are on `docs/site/benchmarks.md`. Dispatch:
  `gh workflow run benchmarks.yml --ref main -f full=false -f models=true`.
- Third-party actions (anything that is not GitHub's own `actions/*`) are
  pinned to a full commit SHA with the release in a trailing comment,
  `owner/repo@<sha> # vX.Y.Z`, which is the form Dependabot rewrites in place.
  A tag is a pointer its owner can move, and every step of `release.yml`'s
  `publish` job can mint the OIDC token nuget.org trusts. To pin a new one:
  `gh api repos/<owner>/<repo>/commits/<tag> --jq .sha`.
- `foundation/tools/ci-checks/assert-workflows.py` pins all of the above and
  fails when a workflow drifts. Run it locally after any workflow edit.
- `foundation/tools/ci-checks/assert-packages.ps1` opens every packed
  `.nupkg`, checks icon, README, MIT licence and area tags, and reconciles
  `docs/site/api/index.md` and `docs/site/api-maui/index.md` against the public
  namespaces exported by the packed assemblies, documented dependency versions
  in `README.md` and `THIRD-PARTY-NOTICES.md` against packed `.nuspec`
  dependencies, and required sample/upgrade guide links. The Windows pack lane
  runs it on every PR.
- The Windows pack lane also re-packs the solution under
  `-p:MinVerVersionOverride=9.9.9` into `artifacts/packages-stable` and runs
  `assert-packages.ps1 -StableOverride 9.9.9` against it, proving a stable
  release tag will not fail `NU5104` (see "DataIngestion stays prerelease"
  above).

Local gate before a PR that touches packaging, documentation or workflows:

```
dotnet tool restore
dotnet restore QavrenEdge.slnx
dotnet build QavrenEdge.slnx -c Release
dotnet pack QavrenEdge.slnx -c Release -o artifacts/packages
pwsh foundation/tools/ci-checks/assert-packages.ps1 -PackagesDir artifacts/packages
dotnet pack QavrenEdge.slnx -c Release -o artifacts/packages-stable -p:MinVerVersionOverride=9.9.9
pwsh foundation/tools/ci-checks/assert-packages.ps1 -PackagesDir artifacts/packages-stable -StableOverride 9.9.9
dotnet docfx metadata docs/site/docfx.maui.json
dotnet docfx docs/site/docfx.json --warningsAsErrors
python foundation/tools/ci-checks/assert-workflows.py
dotnet format QavrenEdge.slnx --verify-no-changes --no-restore
```

`dotnet run -p:TargetFrameworks=net10.0` on a test project re-restores the
projects it references for that single TFM; run `dotnet restore` on the
solution again before `dotnet format`, or it reports `IDE0005` on every file.

## Documentation facts and evidence refresh

Never maintain parallel version lists in prose or scripts. Each published fact
has one authoritative source in the tree:

| Published fact | Authoritative source | Automated check |
|---|---|---|
| Package count, package IDs, TFMs and NuGet dependency versions | `src/*/*.csproj`, `Directory.Packages.props` and packed `.nupkg` `.nuspec` files | `assert-packages.ps1` (against `README.md` and `THIRD-PARTY-NOTICES.md`) |
| Native SQLite, `sqlite-vec`, SQLCipher and LibTomCrypt versions | `foundation/native/versions.json` and `ISqliteNativeProvider.Describe()` | `Qavren.Edge.Provider.Tests`, `Qavren.Edge.Sqlite.Tests`, `Qavren.Edge.Sqlite.Cipher.Tests` |
| Public namespace-to-package mappings | Packed `.dll` metadata inside `artifacts/packages/*.nupkg` and generated DocFX `.yml` UIDs | `assert-packages.ps1` and `dotnet docfx docs/site/docfx.json --warningsAsErrors` |
| OS minimums, RIDs and Android ABIs | `<SupportedOSPlatformVersion>` in `src/*/*.csproj`, `ExecutionProviderPolicyResolver` (`5006`), `GenAiRuntimeSupport` (`7004`) | `ci.yml` managed-asset assertions and startup unit tests |
| Error codes and ranges | `foundation/src/Qavren.Edge.Core/EdgeErrorCode.cs` and `foundation/docs/errors.md` | `Qavren.Edge.Core.Tests` error-range assertions and DocFX link checks |
| Committed vs external ingestion test fixtures | `ingestion/tests/fixtures/manifest.json` and `ingestion/tests/fixtures/realworld-corpus.json` | `FixtureDriftTests`, `RealWorldCorpusManifestTests`, `RealWorldCorpusCoverageTests` |
| Sample guide and consumer upgrade links | `foundation/samples/Qavren.Edge.Sample/README.md`, `docs/site/upgrading.md`, `docs/site/toc.yml`, `docs/site/docfx.json` | `assert-packages.ps1` and `dotnet docfx docs/site/docfx.json --warningsAsErrors` |

### Refreshing benchmark and upgrade evidence

1. **Performance changes:** When a change modifies SQL query shape, indexing,
   chunking, tokenization, session setup or native pins, rerun the affected
   BenchmarkDotNet filter locally (`dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -f net10.0 -p:TargetFrameworks=net10.0 -- --filter '*Target*'`)
   or dispatch `benchmarks.yml` on comparable hardware. Record the commit SHA,
   date, OS, SDK/runtime, CPU and SIMD/int8 kernel flags, job configuration
   (`ShortRun` vs `--full`), mean and BenchmarkDotNet error bar (half the 99.9%
   confidence interval) from `artifacts/benchmarks/results/`. State whether a
   result was measured on a desktop/CI host or on a physical mobile device.
2. **Historical exceptions:** Keep a historical table or row in
   `docs/site/benchmarks.md` only when the original dedicated machine or runner
   image is unavailable for a matched rerun. Label the table or row historical
   at the point of use (naming the pre-fix date/revision and the superseding
   fix) and publish a current rerun from an available host beside it. Never
   leave an unlabelled pre-fix measurement in an active table.
3. **Consumer upgrade rehearsals:** Before cutting a release that changes
   startup, storage, model markers or migrations, rehearse an upgrade in a
   disposable consumer outside the repository using the previous release's
   packages and locally packed candidate packages (`artifacts/packages`) from
   separate feeds. Back up the original database and any SQLCipher key before
   running upgraded migrations, verify existing searches, compatibility guards
   and recovery steps, and confirm restoring the backup works when downgrade is
   unsupported.
4. **Generated site output:** Leave `docs/site/_site/`,
   `docs/site/api/reference/` and `docs/site/api-maui/reference/` untracked.

## Docs site

`https://edge.qavrensolutions.com` is a DocFX site (`docs/site/`), built by
`docs.yml` on every PR and deployed to GitHub Pages on every push to `main`.
Repository markdown is pulled in from where it lives and mirrored under
`repo/`; the API reference is generated from the packages' XML documentation
(`Qavren.Edge.Maui` and `Qavren.Edge.Ingestion.Ocr` as `net10.0-android` from `docs/site/docfx.maui.json`, run
first and ungated because DocFX warns about its `net10.0`-only project reference;
everything else as `net10.0` from `docs/site/docfx.json`). The gated build runs with
`--warningsAsErrors`, so an unresolved link in any README that
is part of the site fails the PR: link to documentation files by relative path
and to source or samples by absolute GitHub URL.

The navbar nests one level only, so Decisions, API reference and MAUI API are sections with
their own folder TOC and overview page (`docs/site/decisions/`, `docs/site/api/`,
`docs/site/api-maui/`); the generated API pages land under `api/reference/` and
`api-maui/reference/`, which are gitignored. After adding or renaming an ADR run
`python docs/site/tools/generate-decisions.py` to regenerate the Decisions section.

Local build: `dotnet tool restore` once, then
`dotnet docfx docs/site/docfx.json --serve` and open the printed URL.

GitHub Pages is configured with `build_type: workflow` and the custom domain;
DNS is a `CNAME edge -> qavren-oss.github.io` record on Cloudflare, not
proxied. If the certificate ever lapses, GitHub reissues it once the record
resolves; nothing in the repo holds it.

## Verification evidence

- The tier-0 GenAI smoke (`tier0-genai-smoke.yml`, manual) links ONNX Runtime
  GenAI and generates one token over the committed fixture model on Windows,
  Linux, unpackaged WinUI, an Android emulator, an iOS simulator and Mac
  Catalyst. All six legs passed in
  [run 34637304766](https://github.com/qavren-oss/qavren-edge/actions/runs/34637304766).
  The packaged (MSIX) WinUI path is not covered: the repository has no signing
  identity.
- The `release.yml` dry run
  [34716740504](https://github.com/qavren-oss/qavren-edge/actions/runs/34716740504)
  produced 17 packages, 17 symbol packages, 3 native archives, the SBOM and
  the checksum file.
- The trim-smoke evidence for ingestion is in `ingestion/README.md`.

## Bootstrap history

| Item | Done |
|---|---|
| `main` exists and CI reports on it | 2026-09-10 |
| Branch protection applied | 2026-09-12 |
| `Qavren.` prefix reserved on nuget.org | 2026-09-11 |
| Added to the workspace CI audit roster | 2026-09-12 |
| `release.yml` dry run green | 2026-09-12 |
| Trusted publishing policy created; `release.yml` switched to OIDC | 2026-09-12 |
| `IEdgeModelPaths` moved to Core (PR #32) | 2026-09-23 |
| XML-doc gate: `CS1591` an error for every shipped package | 2026-09-23 |
| Benchmark suite + `benchmarks.yml` | 2026-09-23 |
| 1.0 wording + DataIngestion stable-tag guard | 2026-09-23 |
| Merge queue on `main` | 2026-11-11 |
