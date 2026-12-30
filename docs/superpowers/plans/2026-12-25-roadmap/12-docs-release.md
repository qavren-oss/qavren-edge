# 12 · Documentation and release checks

**Next release, then repeat for behavior changes.** Make package instructions match the branch being released. Let a new consumer install the right packages, run the sample, upgrade an existing database safely and judge the evidence behind performance claims.

## 1. Reconcile the target branch

- [x] Compare the release candidate with [upstream change 114](https://github.com/qavren-oss/qavren-edge/pull/114). At local revision `907698c` the README lists Microsoft.Extensions.AI 10.10.0 and Markdig 1.4.0 while the pins are 10.11.0 and 1.5.1. Upstream `94f8abd` already updates the README and API mappings for newer dependencies. Use the target branch's actual metadata. Avoid copying historical values into a newer branch.
- [x] Compare [central pins](../../../../Directory.Packages.props), project overrides, evaluated package IDs, built package dependencies, root and package READMEs and [third-party notices](../../../../THIRD-PARTY-NOTICES.md). Correct the stale Markdig notice. Remove duplicate version numbers from prose where an authoritative link works. Keep dependency and native component versions distinct.
- [x] Verify [the API index](../../../../docs/site/api/index.md) against generated metadata and packed assemblies. Check the four ingestion satellites and the three SQLite native, Cipher and provider namespaces separately. Account for namespaces spread across assemblies, the metapackage and the separate MAUI metadata pass. Check the package count after any new adapter.
- [x] Compare [the landing page](../../../../docs/site/index.md), root README, area READMEs, sample targets and startup runtime guards. Distinguish framework minimums from shipped native assets. Include Android chat ABI limits, the Intel macOS ONNX restriction, iOS and Mac Catalyst floors, and the difference between native SQLite availability and model runtime support.

## 2. Give consumers a tested start and upgrade path

Plan 08 adds file-backed WAL backup and rejects overlapping key rotation. The
[candidate upgrade notes](../../../../docs/site/upgrading.md#online-backup-in-the-candidate-packages)
and [host rehearsal](STATUS.md#plan-08--backup-and-maintenance) cover the change.

- [x] Create `foundation/samples/Qavren.Edge.Sample/README.md` and link it directly from the root README and `docs/site/getting-started.md`. Include SDK and workload prerequisites, [native assets](../../../../foundation/native/README.md), platform tooling, model storage, permissions, signing and a tested launch sequence for each documented host. Label build-only paths.
- [x] Walk through the sample with a fresh app-data directory. Create and query a note, inspect diagnostics, approve an embedding download, ingest a small document, search it and request a citation. Explain which collection each page uses. The current Ask page queries notes. Demonstrate ingested documents only after [03](03-scoped-retrieval.md) wires that path. Document offline, declined and insufficient-space outcomes.
- [x] Until [01](01-embedding-consent.md) ships, correct the unconditional download claim in the README, ONNX package README and landing page. Explain the current default source and ingestion startup behavior. After shipment, replace the workaround with explicit provisioning and show chat and embedding approvals independently.
- [x] Create `docs/site/upgrading.md` and add it to `docs/site/toc.yml`. Write for NuGet consumers. Cover package combinations and versions, the DataIngestion prerelease exception, supported targets, native provider choice, behavioral changes, migrations already owned by the app, model storage and rollback limitations.
- [x] Rehearse an upgrade in a disposable consumer using previous and candidate packages from separate feeds. Keep a tested backup of the original database and keys. Verify migrations, search results, old recipe detection and the explicit recovery path. Document safe restore or rebuild when downgrade is unsupported. Include [02](02-index-migrations.md) and [08](08-backup-maintenance.md) only as those capabilities ship.

## 3. Repair evidence and automate repeatable checks

- [x] In `ingestion/tests/fixtures/README.md` replace the empty-corpus claim with the actual [manifest](../../../../ingestion/tests/fixtures/realworld-corpus.json) and explain producer coverage, hashes, optional downloads and tier-three execution. Ensure the example IDs exist. Keep third-party document bytes outside the repository.
- [x] In [benchmarks](../../../../docs/site/benchmarks.md) label the old filtered-hybrid tables as historical at the point of use. Rerun the affected cases on comparable hosts with the issue #36 fix. Retain build revision, flags, CPU, error bars and artifacts. Identify host-only results explicitly. Keep a historical row if its original machine is unavailable. Link quality results from [05](05-retrieval-evaluation.md) separately.
- [x] Extend `foundation/tools/ci-checks/assert-packages.ps1` or an adjacent focused check to compare declared package mappings and documented dependency versions to existing build artifacts. Use the Windows pack job for package checks and the docs workflow for generated UID and link checks. Avoid hard-coded duplicate version inventories.
- [x] Prove the check catches one stale dependency, a wrong satellite mapping and a missing sample link using temporary fixture copies. Verify the unchanged release tree passes. Keep new checks compatible with the stable-tag package assertion and update `assert-workflows.py` only if its workflow contract changes.
- [x] Update `docs/maintainers.md` with the commands, source of each fact, evidence refresh process and the condition for accepting an explicit historical exception. Leave generated `_site` output untracked.

## Verification

From the repository root, use the same workloads and native artifacts as the [docs](../../../../.github/workflows/docs.yml) and [pack](../../../../.github/workflows/ci.yml) jobs. Run the pack step on the configured Windows host.

```powershell
dotnet tool restore
dotnet docfx metadata docs/site/docfx.maui.json
dotnet docfx docs/site/docfx.json --warningsAsErrors
dotnet pack QavrenEdge.slnx -c Release -o artifacts/packages
./foundation/tools/ci-checks/assert-packages.ps1 -PackagesDir artifacts/packages
dotnet build foundation/samples/Qavren.Edge.Sample -c Debug -f net10.0-android
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

Host verification evidence (DocFX `--warningsAsErrors`, packed `.nupkg` README and link inspection, clean consumer `dotnet add package` install, two-feed encrypted `1.0.1` → candidate upgrade and backup-restore rehearsal, Android and Windows sample compilation) is recorded in [STATUS.md](STATUS.md). The nine-assembly Release runner passed on the Android API 33 emulator, iOS simulator, Mac Catalyst (Apple Silicon) and Windows with the toolchain exceptions and skip counts recorded in [STATUS.md](STATUS.md). The [Windows sample walkthrough](STATUS.md#windows-sample-follow-up--2026-12-28) and Mac Catalyst sample runs covered consent, indexing, retrieval and extractive citations. The [Android API 33 emulator](STATUS.md#workspace-and-android-follow-up--2026-12-28) covered embedding consent, Markdown ingestion through the system picker, a cold restart without a default network, offline search and extractive citations. The [LLVM-enabled iOS Release sample](STATUS.md#ios-llvm-follow-up--2026-12-28) covered model reuse, Markdown ingestion through Files, search and a cited extractive answer after simulator reboot. The [Pixel 10 Pro XL walkthrough](STATUS.md#plan-12-pixel-sample-walkthrough--2026-12-30) covered consent (decline and approve), Markdown ingestion through the system picker, search, a cited extractive answer and a cold restart with the app's network blocked.

Untested: any physical iPhone (not scheduled), TalkBack and larger text sizes, the chat model and model-generated answers on a phone, airplane mode, approving a download while offline and the insufficient-space outcome.

- [x] Follow the published links in the built site and inspect the actual NuGet README files. Confirm the install commands work in a clean consumer. Run the documented sample on a device and verify the upgrade rehearsal against a retained database. Record any untested platform explicitly. No publishing or tagging is required to verify this plan.

[Roadmap and shared checks](README.md)
