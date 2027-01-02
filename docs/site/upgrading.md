# Upgrading

Guidance for NuGet consumers moving an existing `1.0.x` (`1.0.0`, `1.0.1` or `1.0.2`) application to the latest `Qavren.Edge` release. Coming from `1.1.0`, read the next section only.

## From `1.1.0` to `1.2.0`

- **No index rebuild.** Databases written by `1.1.0`, plain or SQLCipher, open, search and take writes as before.
- **Chat reasoning** left the answer text. See [Chat reasoning](#chat-reasoning).
- **`Markdig` moves to `1.8.0`.** It splits a few Markdown blocks differently, such as a paragraph directly below link definitions. Stored documents keep their chunks until they change.
- **The bundled SQLite moves to `3.55.0` and SQLCipher to `4.22.0`.**
- **New and optional:** [`Qavren.Edge.Ingestion.Ocr`](../../ingestion/src/Qavren.Edge.Ingestion.Ocr/README.md) reads photos and scanned PDFs, and `AddCompositeRetriever` in `Qavren.Edge.Rag` searches several stores in one question. Text recognition in PDFs stays off until you set `PdfOcrMode.ScannedPages`.

## Package combinations and versions

Keep every installed `Qavren.Edge.*` package on the same release version. Mixing `1.0.x` and newer `Qavren.Edge.*` packages in one dependency graph is unsupported.

- **Standard SQLite stack:** Install `Qavren.Edge` (metapackage pulling `Qavren.Edge.Core`, `Qavren.Edge.Sqlite` and `Qavren.Edge.Sqlite.Native`). Add `Qavren.Edge.Maui` in `.NET MAUI` apps.
- **Encrypted SQLite stack:** Do **not** reference the `Qavren.Edge` metapackage (it brings `Qavren.Edge.Sqlite.Native`). Reference `Qavren.Edge.Core`, `Qavren.Edge.Sqlite` and `Qavren.Edge.Sqlite.Native.Cipher` directly, plus `Qavren.Edge.Maui` if on MAUI.
- **Embeddings, vector search and ingestion:** Add `Qavren.Edge.Embeddings.Onnx`, `Qavren.Edge.VectorData` and `Qavren.Edge.Ingestion`, plus only the satellites you use: `Qavren.Edge.Ingestion.Onnx` (preset tokenizer, model revision projection and resource throttle), `Qavren.Edge.Ingestion.Pdf` (PdfPig, **Apache-2.0**), `Qavren.Edge.Ingestion.OpenXml` (DOCX), `Qavren.Edge.Ingestion.Ocr` (photos and scanned PDFs), `Qavren.Edge.Ingestion.Rag` (scoped retrieval) and `Qavren.Edge.Ingestion.DataIngestion`.
- **Chat and RAG:** Add `Qavren.Edge.Chat.Onnx` for on-device ONNX Runtime GenAI chat and `Qavren.Edge.Rag` for retrieval-augmented generation and citations (`Qavren.Edge.Rag` has no ONNX dependency and works standalone over remote or extractive `IChatClient` implementations).

### The `DataIngestion` prerelease exception

`Qavren.Edge.Ingestion.DataIngestion` depends on `Microsoft.Extensions.DataIngestion.Abstractions`, which ships only as a prerelease package. NuGet rule `NU5104` forbids a stable package from depending on a prerelease dependency, so on every stable suite release `X.Y.Z`, `Qavren.Edge.Ingestion.DataIngestion` is published as `X.Y.Z-preview` (and on a prerelease tag `X.Y.Z-rc.1`, as `X.Y.Z-rc.1`). Name that exact version when adding or updating the package, with the `X.Y.Z` of your other `Qavren.Edge.*` packages. Do not use `--prerelease`: it installs the older `X.Y.Z-rc.1`, because NuGet sorts `rc` after `preview`.

```powershell
dotnet add package Qavren.Edge.Ingestion.DataIngestion --version X.Y.Z-preview
```

### Transitive dependency pins

Check your application's direct package pins for conflicts when upgrading:

- `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.Abstractions` and `Microsoft.Extensions.VectorData.Abstractions` move from `10.10.0` (`1.0.0`) / `10.11.0` (`1.0.1` and `1.0.2`) to `10.11.1`.
- `Microsoft.Data.Sqlite.Core`, `System.IO.Hashing` and `Microsoft.Extensions.{DependencyInjection,Hosting,Logging,Options}.Abstractions` move to `10.0.16`.
- `Markdig` moves to `1.8.0`. `Microsoft.ML.Tokenizers` stays at the `2.0.1` of `1.0.1` and `1.0.2`; `1.0.0` used `2.0.0`.
- `Microsoft.Maui.Controls` moves from `10.0.101` (`1.0.0`) / `10.0.120` (`1.0.1` and `1.0.2`) to `10.0.130`. An app that references `Qavren.Edge.Maui` and pins an older version, directly or through `MauiVersion`, must raise the pin. Otherwise restore reports a package downgrade (`NU1605`).
- `Microsoft.ML.OnnxRuntime` (`1.30.0`), `Microsoft.ML.OnnxRuntimeGenAI` (`0.15.2`), `PdfPig` (`0.1.16`), `DocumentFormat.OpenXml` (`3.5.1`) and `SQLitePCLRaw.core` (`3.0.5`) keep the versions they had in `1.0.1` and `1.0.2`.

## Supported targets and native provider choice

Pure-managed packages (`Core`, `Sqlite`, `VectorData`, `Ingestion`, `Ingestion.Pdf`, `Ingestion.OpenXml`, `Ingestion.DataIngestion`, `Ingestion.Rag`, `Rag`) target `net10.0`. Platform minimums are set by the native packages in your graph:

| Stack | Android | iOS / Mac Catalyst | Desktop `.NET 10` RIDs |
|---|---|---|---|
| `Sqlite.Native` or `Sqlite.Native.Cipher` | API 21 (`arm64-v8a`, `x86_64`, `armeabi-v7a`) | 15.0 | `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64` |
| + `Onnx` / `Embeddings.Onnx` / `Ingestion.Onnx` | API 24 (`arm64-v8a`, `x86_64`, `armeabi-v7a`) | 15.1 | `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64` (`osx-x64` raises `5006` at startup) |
| + `Chat.Onnx` | API 24 (`arm64-v8a`, `x86_64` only; `armeabi-v7a` raises `7004` at startup) | 15.4 (+ iOS memory entitlements) | `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64` |

`UseSqliteNative()` and `UseSqliteNativeCipher()` cannot coexist in one application (`MultipleNativeProvidersRegistered`, `1003`). Switching an existing deployment from plaintext SQLite to SQLCipher requires creating a fresh encrypted database and migrating or re-ingesting records; opening an existing plaintext database file with a SQLCipher key fails with `DatabaseKeyRejected` (`4001`).

## Behavioral changes

### Chat reasoning

The `<think>` block a model such as Qwen3 opens its reply with is no longer part of `ChatResponse.Text` or `update.Text`. It arrives as `TextReasoningContent` in `Contents`. Remove any code that cuts the block out of the text, and read `Contents` if the app shows the thinking. A reply that runs out of tokens while still thinking has an empty `Text`.

### iOS and Mac Catalyst startup and diagnostics

For scene-based MAUI apps, register a `MauiUISceneDelegate` and declare the scene in `Info.plist`. See the sample's [delegate](https://github.com/qavren-oss/qavren-edge/blob/main/foundation/samples/Qavren.Edge.Sample/Platforms/iOS/AppDelegate.cs) and [manifest](https://github.com/qavren-oss/qavren-edge/blob/main/foundation/samples/Qavren.Edge.Sample/Platforms/iOS/Info.plist). The sample uses the same scene configuration in `Platforms/MacCatalyst`. The MAUI bridge observes app-wide background and foreground notifications. Initial launch does not emit `Resumed`.

On AOT-only iOS, `OnnxOptions.BridgeNativeLogging` now defaults to `false`. Remove any explicit `true` override. ORT 1.30.0 tries to generate code at runtime for the managed callback, which can prevent embedding sessions from starting. ORT's native log sink and Qavren.Edge diagnostics remain available.

### 1. Explicit embedding provisioning and offline startup

In `1.0.x`, `AddOnnxIngestion` and `AddOnnxEmbeddings` resolved model files through first-use downloads, causing a clean install to perform HTTP requests during host startup or the first embedding call.

In this release:

- Built-in ONNX embedding sessions, tokenizers, startup tasks and ingestion preparation resolve **locally only**. Host startup succeeds offline with an empty model directory.
- Before calling `GenerateAsync`, string-based vector `UpsertAsync` / `SearchAsync` / `HybridSearchAsync`, `GetRecipeAsync` or `IIngestionPipeline.RunAsync`, inspect `IEmbeddingModelProvisioner.Plan()` and call `ProvisionAsync(plan)` after user approval. Unapproved calls throw `EdgeModelProvisioningException` (`ModelNotProvisioned`, `5052`) before mutating ingestion state.
- While the embedding model is missing, `IIngestionPipeline.GetStatusAsync` succeeds with `RecipePending == true` (empty `RecipeHash` and `0` `RecipeStaleCount`), and `RemoveDocumentAsync`, `RemoveSourceAsync`, `PruneAsync` and `IEdgeDiagnostics.Report()` remain operational.
- `ProvisionModelAtStartup`, `WarmUpEmbeddingsAtStartup` and `WarmUpSessionAtStartup` for embedding registrations also resolve locally only; leave them off when the app must open SQLite before user consent.
- Chat provisioning remains independent through `IChatModelProvisioner`. Approving one never authorizes the other:

```csharp
// Embedding approval (use GetRequiredKeyedService<IEmbeddingModelProvisioner>(name) for named generators)
var embeddings = services.GetRequiredService<IEmbeddingModelProvisioner>();
var embedPlan = embeddings.Plan();
if (!embedPlan.IsProvisioned)
{
    if (!embedPlan.FitsOnDisk || !await ConfirmEmbeddingDownloadAsync(embedPlan)) return;
    await embeddings.ProvisionAsync(embedPlan, progress, ct);
}

// Independent chat approval
var chat = services.GetRequiredService<IChatModelProvisioner>();
var chatPlan = chat.Plan();
if (!chatPlan.Provisioned)
{
    if (!chatPlan.FitsOnDisk || !await ConfirmChatDownloadAsync(chatPlan)) return;
    await chat.ProvisionAsync(progress, ct);
}
```

- **Custom extensibility hooks:**
  - Custom `IEdgeModelPaths` implementations used with `IEmbeddingModelProvisioner.Plan()` must also implement `IOnnxModelPathPreview` (`ModelsPath` without creating directories).
  - Custom `IOnnxModelSource` implementations that read local storage must implement `ILocalOnnxModelSource` (`IsLocalSource => true`) to participate in local-only embedding resolution.
  - Custom `IOnnxModelStore` implementations must implement `ResolveLocalAsync` (its default interface method fails closed with `5052`) and `IOnnxModelProvisioningStore` if using `IEmbeddingModelProvisioner`.

### 2. Embedding-space identity and `1.0.x` ingestion collections

DI-managed ingestion collections now pin `active_embedding:<collection>` inside the prefixed ingestion metadata table (`qedge_ingest_meta` by default) during the first write transaction, before any chunk window or run row commits.

- **ONNX bridge:** `AddOnnxIngestion` computes a deterministic `ChunkModelProfile.EmbeddingRevision` from the preset's ordered manifest file paths, roles and SHA-256 digests, tokenizer configuration, pooling, normalization, tensor names and sequence buckets. Changing any of those invalidates compatibility even when dimensions match. This release also changed the [tokenization itself](#5-token-ids-now-match-the-reference-tokenizer).
- **External generators:** Applications using `AddIngestion` without `AddOnnxIngestion` must set a non-empty `EmbeddingRevision` on `IngestionOptions.Model` (`o.Model = o.Model with { EmbeddingRevision = "my-encoder-v1" };`). Omitting it fails with `IngestionOptionsInvalid` (`6005`) before opening the source.
- **Pre-existing `1.0.x` ingestion collections:** A populated ingestion collection created by `1.0.0`, `1.0.1` or `1.0.2` has rows in its data/vector tables without an `active_embedding:<collection>` entry. To prevent silent cross-model corruption, managed `RunAsync`, `EdgeVectorStoreMediWriter.WriteAsync`, and DI-resolved `SearchAsync` / `HybridSearchAsync` / `UpsertAsync` reject that collection with `EdgeIngestionException` (`IngestionRecipeChanged`, `6009`) before opening sources or calling the embedding generator. `GetStatusAsync`, `RemoveDocumentAsync`, `RemoveSourceAsync` and standalone non-ingestion `EdgeVectorStore` collections (such as typed `AddVectorCollectionMigration<TKey, TRecord>` tables) continue to work unchanged.
- **Recovery path (separate-collection rebuild):** Keep the database's existing migration numbers intact, register a new collection name at two unused migration versions above your highest existing version, and re-ingest from your source documents. See [Rebuilding after a model change](../../ingestion/README.md#rebuilding-after-a-model-change).

### 3. Failed-refresh recovery and `StrictRecipe`

- When a same-space refresh fails during extraction on a document that already has indexed chunks, the runner keeps the prior chunks searchable as last-known-good content, preserves the last successful content and recipe hashes, counts the row in `RecipeStaleCount`, refuses to use it as a vector-reuse donor, and retries automatically on the next run even when file size and timestamp have not changed. Never-indexed files (`ChunkCount == 0`) still record a terminal failure for unchanged bytes and recipe.
- `IngestionOptions.StrictRecipe = true` now validates selected `DocumentSourceItem` handles before `BeginRunAsync`, so a `6009` refusal writes no run row.

### 4. Structured chunking

Default plain and Markdown hashes are unchanged. Auto now indexes DOCX
outline headings, so existing DOCX files refresh once. CSV stays plain until
`AddCsvExtractor(hasHeader: true)` or `false` is registered. Changing a selected
custom chunker version or changing normalization can also require a refresh.
Custom extractors route by advertised input type. If an extractor previously
relied on changing its output type, declare the intended route and bump its
version. Multi-type extractors may require a one-time refresh. Strict recipe
mode raises 6009 before writing drifted documents. These changes consume no
migration versions. See [chunker selection](../../ingestion/README.md#selecting-a-chunker).

### 5. Token ids now match the reference tokenizer

`1.0.x` split text for every shipped preset differently from the tokenizer the
models were trained with. It joined words across a line break, so the last
word of a heading path ran into the first word of the chunk. It kept `_`
inside words, dropped the ASCII symbols `$ + < = > ^ | ~` and the backtick,
and turned most accented words into the unknown token. All four presets now
produce the ids of the Hugging Face tokenizer at each preset's pinned revision.

- **Existing vectors must be made again.** Vectors made by `1.0.x` are
  consistent with each other but not with new ones. Never mix the two in one
  index or search old vectors with a new query vector.
- **Managed ingestion collections refuse to mix them.** The embedding revision
  that `AddOnnxIngestion` derives changed from `onnx-v1` to `onnx-v2`, so
  search and `RunAsync` raise `IngestionRecipeChanged` (`6009`) on a collection
  made by `1.0.x` or by an earlier preview. Rebuild from your sources, either
  into a [separate collection](../../ingestion/README.md#rebuilding-after-a-model-change)
  or with a [staged migration](../../ingestion/README.md#staged-index-migration).
  The same preset is a valid target. The old collection cannot be searched
  during the rebuild, and `RollbackAsync` to it raises `6009`, because this
  release no longer contains the old tokenization.
- **Nothing guards vectors you store yourself.** If your app keeps embeddings
  outside managed ingestion, for example with `AddVectorCollectionMigration`,
  re-embed every row before the first search with this release.
- **Change an `EmbeddingRevision` you set by hand.** An app that uses these
  embeddings without `AddOnnxIngestion` must change its own value. If it does
  not, chunks whose text is unchanged keep their old vectors and no error is
  raised. With `AddOnnxIngestion`, a hand-copied older value raises `6005`.
- **Chunk boundaries move.** Token counts change in both directions. In total
  they rose by 9.7% over this repository's Markdown and by 6.6% over its C#
  source, so a document can produce more chunks. The WordPiece tokenizer id in the recipe changed from
  `wordpiece:` to `wordpiece-v2:`.
- `IEdgeTokenizer.IndexByTokenCount` now returns an index into the text you
  passed, as documented. It used to return one into the normalized copy.
- Text over the sequence limit is still cut at a word, where the reference cuts
  inside one. Characters added to Unicode after the reference's own tables can
  also differ. So can a vocabulary of your own that contains combining marks
  which are not stripped, such as musical stems, because their order is kept as
  written. No shipped vocabulary contains one.
- Chunking one very long paragraph that has neither whitespace nor ASCII
  punctuation other than square brackets, such as unspaced Chinese, can take
  time that grows with the square of its length when it is cut into many chunks.
  With a tokenizer you supply, or with special tokens you spell your own way,
  that can happen for any paragraph without a space.

### 6. Sleep has a deadline

In `1.0.x`, going to the background waited for every lifecycle observer,
however long it took. The whole sleeping chain now shares one deadline,
`EdgeOptions.SleepTimeout`, which defaults to four seconds.

- At the deadline the token passed to `OnSleepingAsync` is cancelled and the hub
  stops waiting for the current observer. Event 202 (`LifecycleObserverCutOff`)
  names it. Later observers are still called, with a token that is already
  cancelled.
- If you wrote an `IEdgeLifecycleObserver`, pass that token to your work and
  return the task promptly. The deadline cannot interrupt code that blocks
  before its first `await`.
- Full-text merges and WAL checkpoints that do not fit are skipped. No
  committed data is lost.
- To change the limit, use `edge.Configure(o => o.SleepTimeout = TimeSpan.FromSeconds(2))`.
  `Timeout.InfiniteTimeSpan` removes it.

## Optional staged migration

Keep the original ingestion registration. Reserve one unused migration version
above every shipped migration for `AddIndexMigrations`. Register an independent
keyed target profile, approve its model and provide a stable source inventory
with expected search hits. [Staging and recovery](../../ingestion/README.md#staged-index-migration)
covers interruption, storage, rollback and cleanup. Use logical snapshots or
the ingestion RAG adapter for reads and the pipeline for all writes. Retain
the original model and a tested backup. An older binary cannot follow the new
active pointer. Restore a compatible backup before downgrading.

## Online backup in the candidate packages

`BackupAsync` extends `IEdgeDatabase` without changing the interface. It supports
file-backed Edge WAL databases. Reserve a new path in a private directory.
SQLCipher requires an explicit destination key. Sleep and stop cancel a copy.
Wait for completion before restoring or rotating keys. An overlapping backup
fails with `EdgeBackupException` (4101). An overlapping `RekeyAsync` now fails
with `InvalidOperationException` during backup or another rotation.
[Rehearse restoration](../../foundation/README.md#online-backup-and-restore-rehearsal)
before switching paths. No migration version is consumed.

## Migrations, model storage and rollback limitations

- **Monotonic `user_version`:** `Qavren.Edge.Sqlite` records schema progress in SQLite's `PRAGMA user_version` and runs migrations strictly forward. There are no down-migrations. Every `AddIngestion(migrationVersion: N)` call permanently claims `N` and `N + 1` in that database file. Never delete, renumber or reuse versions that have shipped to users; allocate new pairs (`M`, `M + 1`) for rebuilt collections.
- **Model storage across upgrades:** Verified `1.0.x` model bundles vary in marker metadata. On upgrade, `OnnxModelStore` re-verifies existing complete files on disk against every manifest file length and SHA-256 digest during local resolution or `ProvisionAsync` and atomically rewrites `.qavren-model.json` without re-downloading valid bytes. Keep a previous model's files on disk for as long as your app still reads an older collection built with that model.
- **Rollback limitations and safe backup procedure:**
  1. Back up with the old application before starting upgraded migrations. If the installed version supports `BackupAsync`, use it with a new private path and an explicit destination key for encrypted data. Otherwise stop all users of the database, close connections and preserve the complete database including any remaining WAL. Keep the matching key separately in secure storage. Rehearse restoration on a separate path before upgrading.
  2. An older `1.0.x` binary opened against a database whose `user_version` was advanced by new migrations will leave the newer `chunks_v2` tables orphaned, and `1.0.x` lacks the `active_embedding:<collection>` guard that prevents incompatible writes.
  3. If you must roll back the application binary after advancing migrations or rebuilding an index, restore the pre-upgrade database backup (and matching encryption key), or drop and rebuild from the authoritative document sources into a clean database for that binary version.

See [Getting started](getting-started.md), the [MAUI sample guide](../../foundation/samples/Qavren.Edge.Sample/README.md) and [Error codes](../../foundation/docs/errors.md) for full wiring examples.
