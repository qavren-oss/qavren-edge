# Roadmap status

26 December 2026 · Phase 1 queued in PR `#115`; Plan `05` complete on `feat/retrieval-evaluation`

## Plan 05 — reproducible retrieval quality evaluation

### Completed and decisions

- Authored versioned evaluation fixtures `ingestion/tests/fixtures/retrieval-eval.json` (`2026-12-26.1`, 32 documents across 8 sources including the 20 `prose` smoke documents, 23 queries across `dev` and `held_out` splits covering `paraphrase`, `exact-identifier`, `repeated-boilerplate`, `near-duplicate`, `conflicting-versions`, `cross-source-similar`, `heading`, `table`, `no-answer`, and `empty-scope`) and `ingestion/tests/fixtures/retrieval-hand-ranked.json` (`2026-12-26.hand.1`, model-free worked rankings). Marked `retrieval-*.json -text` in `.gitattributes` and kept `corpus/**` and `realworld-corpus.json` independent.
- Retained the `RealModelRetrievalTests` MiniLM top-3 `roof.txt` and `1e-3` cosine-distance check as a smoke test over the `prose` subset of `retrieval-eval.json`.
- Implemented reflection-free fixture validation (`RetrievalEvalFixture`) and scoring (`RetrievalScorer`) in `Qavren.Edge.Ingestion.Tests`: normalizes documents and anchors via `TextNormalizer.Normalize`, fails fast on duplicate IDs, invalid ranges, missing documents, ambiguous anchors, non-positive grades and answerable queries without in-scope evidence, computes passage and collapsed-document `Recall@K`, `MRR` and graded `nDCG@K` (`(2^grade - 1) / log2(rank + 1)`), enforces rank-independent scope isolation, evaluates no-answer queries separately only under a declared threshold policy, and computes paired wins, losses, ties and largest regressions by `queryClass`.
- Added `AnswerCitationEvaluationTests` in `Qavren.Edge.Rag.Tests` replaying labeled fixture passages through `RagChatClient` over `ExtractiveChatClient` and `FakeChatClient` to measure lexical marker resolution, citations to relevant passages vs distractors, unsupported answers and thresholded no-answer abstentions separately.
- Added `RetrievalEvaluationRunner` and opt-in `Tier3RetrievalEvaluationTests` (`QAVREN_EDGE_TIER3=1` + `QAVREN_EDGE_MODEL_DIR`) creating a fresh scratch SQLite database per configuration (`plain-vector`, `plain-hybrid`, `heading-vector`, `heading-hybrid`, plus skipped placeholders when `QAVREN_EDGE_NOMIC_MODEL_DIR` or Plan 09 widths are absent), measuring post-`wal_checkpoint(TRUNCATE)` index bytes, cold and warm latencies and managed allocations, and emitting a privacy-safe JSON report without prose, query text or file paths. Documented commands, report schema and host baseline in `docs/site/benchmarks.md` and `ingestion/tests/fixtures/README.md`.

### Verification

- Deterministic tier-1 runs without model environment variables passed (`Qavren.Edge.Ingestion.Tests`: 458 total, 0 failed, 65 skipped; `Qavren.Edge.Rag.Tests`: 90 total, 0 failed), including `[B, A, C]` worked parity at `K = 2` (`Recall@2 = 0.5`, `MRR = 0.5`, `nDCG@2 = (1 / log2(3)) / (1 + 1 / log2(3))`).
- Staged SHA-256-verified `sentence-transformers/all-MiniLM-L6-v2` (`1110a243fdf4706b3f48f1d95db1a4f5529b4d41`) in ignored `artifacts/model-cache` and executed back-to-back baseline runs on `AMD Ryzen 7 5825U` (`1b2c6ce`, .NET `10.0.12`, `AVX2`). Investigated an initial `q-table-sovereign-sla` passage delta between `plain` and `markdown-heading` chunking, traced it to Markdig's `Table.Span.End` omitting the final trailing pipe on a table's last line, trimmed outer pipe delimiters on the table row anchors, and verified identical rankings, index bytes (`528 384 B`) and metrics across consecutive runs with zero scope violations (`heading-vector` `All P-nDCG@5 = 0.9981`, `Held-out P-nDCG@5 = 1.0000`; `heading-hybrid` `All P-nDCG@5 = 0.9971`, `Held-out P-nDCG@5 = 1.0000`; `plain-vector` `All P-nDCG@5 = 0.9787`, `Held-out P-nDCG@5 = 0.9590`).

## Plan 12 — documentation and release checks

### Completed and decisions

- Reconciled central pins (`Directory.Packages.props`), native pins (`foundation/native/versions.json`), packed `.nuspec` dependencies and notices against upstream `94f8abd`. Updated `THIRD-PARTY-NOTICES.md` (`Markdig` `1.6.0`, package attribution and distinct native vs NuGet pin references), removed stale duplicate `Microsoft.ML.Tokenizers 2.0.0` / `PdfPig 0.1.16` prose version mentions in `ingestion/README.md`, `ingestion/src/Qavren.Edge.Ingestion.Pdf/README.md` and `foundation/docs/errors.md`, and updated error entries `6001`, `6005` and `6107` for deferred tokenizer resolution, embedding identity configuration and retained-chunk failure retry behavior.
- Verified exported public namespaces across all 17 packed `.nupkg` artifacts (`System.Reflection.Metadata`). Updated `docs/site/api/index.md` to record that `Qavren.Edge.Onnx` spans `Qavren.Edge.Onnx` and `Qavren.Edge.Core` (`IEdgeModelPaths`), document the `Qavren.Edge` metapackage, and link the separate `Qavren.Edge.Maui` metadata pass (`docs/site/api-maui/index.md`).
- Updated `docs/site/index.md` and `README.md` platform tables to separate `net10.0` managed packages from native floors and distinguish native SQLite availability (`osx-x64` and Android `armeabi-v7a` shipped) from ONNX Runtime (`osx-x64` refused at startup with `5006`) and ONNX Runtime GenAI (`armeabi-v7a` refused at startup with `7004`, Apple `15.4` floor).
- Added `foundation/samples/Qavren.Edge.Sample/README.md` (prerequisites, native staging, permissions, iOS memory entitlements and simulator stripping, `-c Cipher` configuration, per-host build/launch commands, migration and collection map, fresh app-data walkthrough including offline, declined and insufficient-space states) and `docs/site/upgrading.md` (package combinations, `DataIngestion` `-preview` exception, transitive pins, native provider exclusivity, behavioral changes from 01 and 02A, monotonic `user_version` ownership, model marker re-verification and safe backup/restore boundaries). Linked both from `README.md`, `docs/site/getting-started.md`, `docs/site/index.md`, `docs/site/toc.yml` and `docs/site/docfx.json`.
- Replaced the stale empty-manifest note in `ingestion/tests/fixtures/README.md` with the four-document `realworld-corpus.json` coverage (`word`, `libreoffice`, `acrobat`), offline tier-1 checks and opt-in tier-3 execution.
- Reran `VectorSearchBenchmarks` on this `AMD Ryzen 7 5825U` Windows 11 host (`94f8abd`, SDK `10.0.401` / runtime `10.0.12`, `AVX2` without VNNI, ShortRun, `10 000` records, top `10`): `SearchAsync` `19.53 ± 38.93 ms`, `SearchAsync` + filter `15.53 ± 15.76 ms`, `HybridSearchAsync` `19.30 ± 8.71 ms`, `HybridSearchAsync` + filter `17.12 ± 1.81 ms` (`0.88x` unfiltered). Added the host-only rerun table to `docs/site/benchmarks.md`, labeled all four 2026-09 `HybridSearchAsync` + filter rows historical at the point of use, and separated speed results from tier-3 retrieval quality evaluation.
- Extended `foundation/tools/ci-checks/assert-packages.ps1` (without hard-coded version lists or workflow changes) to inspect packed `.nupkg` assemblies and `.nuspec` dependencies against `docs/site/api/index.md`, `docs/site/api-maui/index.md`, `README.md`, `THIRD-PARTY-NOTICES.md` and required sample/upgrade guide links. Documented fact sources, refresh procedures and historical-exception rules in `docs/maintainers.md`. Fixed six pre-existing `dotnet format` whitespace errors in `IngestionValidateStartupTask.cs` and `RecipeComposition.cs`.

### Verification

- Installed `maui` workload `10.0.201` in private SDK `10.0.401`. Packed all 17 `.nupkg` and 17 `.snupkg` packages (`1.0.2-alpha.0.9`) with `1.0.0` `PackageValidation` enabled (`0` warnings, `0` errors), plus the `-p:MinVerVersionOverride=9.9.9` stable-tag pack (`DataIngestion` at `9.9.9-preview`).
- `assert-packages.ps1` passed on `artifacts/packages` and `-StableOverride 9.9.9` on `artifacts/packages-stable`. Verified negative temporary fixture copies caught a stale Markdig `1.4.0` notice, a wrong `Qavren.Edge.Ingestion.Pdf` satellite mapping and a missing sample link. `python foundation/tools/ci-checks/assert-workflows.py` and `dotnet format QavrenEdge.slnx --verify-no-changes --no-restore` passed.
- `dotnet docfx metadata docs/site/docfx.maui.json` (`0` errors) and `dotnet docfx docs/site/docfx.json --warningsAsErrors` (`0` warnings, `0` errors, 1,791 HTML pages) succeeded; verified built HTML pages and packed NuGet `README.md` files, keeping `_site` and generated `reference/` directories untracked.
- Built `Qavren.Edge.Sample` for `net10.0-android` (`0` errors, only upstream `XA0141` on `libmat.so`) and `net10.0-windows10.0.19041.0` (`0` warnings, `0` errors).
- Rehearsed a clean consumer install (`dotnet add package --prerelease` across all 10 top-level packages from `artifacts/packages`) and a two-feed SQLCipher upgrade (`1.0.1` from `nuget.org` → SHA-256-verified backup of `app.db` and 32-byte `app.key` → candidate `1.0.2-alpha.0.9` from `artifacts/packages` with strict `<packageSourceMapping>`): verified `notes` (v1) search continuity, `6009` refusal with unchanged state on legacy `chunks` (v10/11), explicit `chunks_v2` rebuild (v12/13, `user_version=13`), and clean `1.0.1` rollback restore from the retained backup (including `4001` wrong-key rejection).
- Reruns of `Qavren.Edge.Core.Tests` (`134/134`) and `Qavren.Edge.Ingestion.Tests` (`443` total, `64` skipped, `0` failed) passed.
- **Untested platforms / open release checks:** No physical Android device, iOS device/simulator or macOS host is attached to this Windows machine. Interactive sample verification on Android, iOS, Mac Catalyst and Windows UI remains open before tagging a release.

## Plan 02A — index compatibility and checkpoint safety

### Completed and decisions

- Rechecked branch `feat/embedding-consent-offline-startup` and upstream at `94f8abd`. Preserved uncommitted Plan 01 changes. Left Phase B (`B1`, `B2` and fault matrix) untouched as scheduled.
- Derived a stable SHA-256 `EmbeddingRevision` in `OnnxIngestionBuilderExtensions.Project` over the ordered manifest files, roles and digests, tokenizer settings, pooling, layer normalization, output normalization, tensor names and sequence buckets. `ChunkModelProfile.Identity` combines profile ID, `EmbeddingRevision`, resolved dimensions, distance function, ceiling, pooling and prefixes into `IngestionRecipe.EmbeddingIdentity` without file paths or process-local hashes. External generators require an application-supplied `EmbeddingRevision`.
- Persisted `active_embedding:<collection>` in the prefixed ingestion metadata table under the first write transaction (`ClaimAsync` / `BeginRunAsync`) so even an interrupted first window pins the collection's embedding space. Legacy populated collections without an identity marker and any cross-space write or search fail with `IngestionRecipeChanged` (6009) before opening sources or calling an embedding generator.
- Wired `IEdgeVectorCollectionGuard` (`IngestionCollectionGuard`) through DI-managed `EdgeVectorStore`, `EdgeVectorStoreCollection` (`SearchAsync`, `HybridSearchAsync`, `UpsertAsync`) and `EdgeVectorStoreMediWriter`. VectorData owns query-generator selection, including explicit overrides, and `OnnxIngestionStartupTask` rejects query-only generators for document ingestion when prefixes differ.
- Repaired `IngestionRunner.RecordFailureAsync`, `IngestionDocumentStatus.IsTerminal` and `IngestionStateStore.CountAsync` so failed refreshes with retained chunks preserve the last successful content and recipe identity, remain counted as recipe-stale, cannot donate vectors (donor lookup already requires `Indexed`) and retry on subsequent runs even when timestamps and bytes match. Never-indexed failures (`ChunkCount == 0`) remain terminal for unchanged bytes and recipe. Moved `StrictRecipe` checks ahead of `BeginRunAsync` by buffering selected `DocumentSourceItem` handles once without buffering document content.
- Updated root, embeddings, vector-store, ingestion, ONNX bridge and MEDI READMEs, `docs/site/getting-started.md`, `foundation/docs/errors.md`, `EdgeErrorCode.cs` and the MAUI sample (`IngestPage`, `SearchPage`) for explicit separate-collection rebuilds and last-known-good refresh behavior.

### Verification

- Focused Release regression run (`artifacts/a1red4.log`) failed 7 of 18 cases before production changes (both search modes accepted incompatible query generators, equal-width switches wrote in place including after a partial window, and three retained-chunk failures skipped retry). All regressions passed after checkpoint repair, identity pinning, strict pre-run validation, MEDI writer guarding and partial-window recovery (`a2partial.log`, 32 retained + 8 added chunks, plus pre-resume compatible/incompatible search assertions in `DurabilityTests`).
- Reproduced mixed vectors on the `v1.0.1` archive; verified a `VACUUM INTO` copy of its pre-switch database refuses managed queries and writes on this build with zero generator calls and unchanged status (`legacytest.log`, `upgrade-final.log`).
- Release host suites passed on .NET 10.0.12 (`Embeddings` 85/4 skipped in `endA1.log`, `Ingestion.Onnx` 100/12 skipped in `endA2.log`, `Ingestion` 443/64 skipped in `endA3.log` plus 24/24 targeted rerun, `VectorData` 183/0 in `endA5.log`, `Sqlite.Cipher` 13/0 in `endA6.log`, `Ingestion.DataIngestion` 15/0 in `endA7.log`).
- Benchmark consumer built cleanly with zero warnings (`consumer02.log`). Windows x64 trimmed (`Trimmed.log`) and Native AOT (`Aot.log`) smoke binaries passed 10/10 steps and exited 0. Debug Android arm64 sample built cleanly (`sample02.log`, only upstream `XA0141` on `libmat.so`).

## Plan 01 — explicit embedding provisioning and offline startup

## Completed and decisions

- Read all 12 plans, applicable ADRs, specifications, code, examples and tests. Fast-forwarded main from `907698c` to `94f8abd` (9 commits). Preserved upstream #94 startup ordering, #95 host/chat changes and #114 docs. Current worktree is on `feat/embedding-consent-offline-startup` at the same base. No commits or pushes.
- Added explicit keyed provisioning with a read-only manifest snapshot, transfer estimates, policy and disk checks under the model gate. The marker covers all file identities and is replaced atomically. Built-in embedding callers resolve locally, including warm-ups. This supersedes SP2 §10 first-use downloads. Low-level ONNX and chat retain their explicit paths. Custom stores must implement local resolution, custom paths need a non-creating preview for plans.
- Kept startup configuration and schema validation. Deferred tokenizer-dependent recipes and exposed pending status. Recheck local files before a run even if the recipe is cached. Restrict that check to the built-in ONNX generator. Use Ingestion.Tests for the real SQLite host and disable pooling only in its disposable offline fixture.
- Fixed the two-model ORT thread-pool failure exposed by the tests. Supply threading options for a new shared environment and use per-session threads for a preexisting environment. Removed the sample workaround.
- Updated sample consent, progress, cancellation, ingestion/search links, package READMEs, error remediation, site and upgrade guidance. Added Android sample project-reference native assets after the APK was missing SQLite.

## Verification

Windows x64, private SDK 10.0.401 under ignored `artifacts/sdk401`. Use a local TEMP/TMP. Native win-x64 SQLite and Cipher present. TinyModels.HiddenStates, 4 dimensions, synthetic revision of 40 `a` characters, L2 collection, WordPiece fixture and in-process HTTP handler. No live model download.

- Baseline ingestion 421 total, 66 skipped. Reproduced two HTTP requests on clean startup, false readiness after a same-length vocabulary digest change, the two-model session failure and ingestion proceeding after model removal. Targeted Release offline suite passed 8/8.
- A concurrent earlier run exceeded the lifecycle sleep test ceiling (2451 ms vs 2300 ms). The isolated rerun passed. The first removal guard broke two custom generator cases. Restricted it to the built-in generator. Both registration orders passed on rerun.
- Final Release host runs on .NET 10.0.12 had **1,461 passed, 0 failed, 89 skipped**. Skips cover device lanes and unavailable vocabularies and real models. Logs below are local under ignored `artifacts/`.

| Suite | Total | Skipped | Log |
|---|---:|---:|---|
| ONNX | 131 | 4 | final0.log |
| Embeddings | 85 | 4 | final1.log |
| Ingestion.Onnx | 99 | 12 | recheck2.log |
| Ingestion | 429 | 64 | ingestion-final01.log |
| Chat | 489 | 5 | final4.log |
| VectorData | 183 | 0 | final5.log |
| Core | 134 | 0 | core01.log |

- Unchanged benchmark consumer built with zero warnings. Windows x64 trimmed and Native AOT smoke executables exercised the new API and exited 0. Native AOT used runtime 10.0.16 because 10.0.12 ILCompiler hit NU1903. Audit remained enabled.
- Built the Debug Android arm64 sample with local native artifacts and an ignored Android-only MSBuild filter (`artifacts/android.targets`). Inspected the signed APK for `libqedge_sqlite3.so`, its version symbol and 16 KB load segment alignment. The regular multi-target build is blocked here by the missing Apple workload.

## Remaining and risks

- No Android device connected. No Apple workload on this Windows host. Device approval, offline restart, cancellation/resume, accessibility, layout and full-sized model checks remain open. The GenAI 0.15.2 libmat.so dependency triggered XA0141 for 4 KB page alignment.
- Next plans are 02 Phase A only, then 12. Retain Microsoft.Extensions.AI 10.11.1 and check the Markdig 1.6.0 notice in Plan 12. Later work follows the approved order 05, 03, 04, 06, 07, 08, 02B, then conditional 09–11 subject to their feasibility gates.

## Next action

Phase 1 (`01`, `02A`, `12`) host implementation and verification are complete and uncommitted on `feat/embedding-consent-offline-startup`. Remaining Phase 1 release gates are physical-device sample runs on Android and iOS (plus macOS/Windows interactive UI checks). After reviewing or committing Phase 1, start Phase 2 with [05 · Reproducible retrieval quality evaluation](05-retrieval-evaluation.md), followed by `03`, `04`, `06`, `07`, `08`, `02B` and conditional `09–11`.
