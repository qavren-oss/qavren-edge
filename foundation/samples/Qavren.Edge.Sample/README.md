# Qavren.Edge.Sample

Multi-platform .NET MAUI sample exercising SQLite + `sqlite-vec`, SQLCipher rekeying, ONNX Runtime embeddings, `Microsoft.Extensions.VectorData` search, document ingestion, local ONNX Runtime GenAI chat and citation-backed RAG in one app.

Source files live in [`foundation/samples/Qavren.Edge.Sample`](https://github.com/qavren-oss/qavren-edge/tree/main/foundation/samples/Qavren.Edge.Sample). Service registration and migration numbering are in [`MauiProgram.cs`](https://github.com/qavren-oss/qavren-edge/blob/main/foundation/samples/Qavren.Edge.Sample/MauiProgram.cs).

## Prerequisites

1. **.NET 10 SDK** matching [`global.json`](https://github.com/qavren-oss/qavren-edge/blob/main/global.json) (`10.0.401` with `latestFeature` roll-forward).
2. **MAUI workloads** (`10.0.201`):
   ```powershell
   dotnet workload install maui --version 10.0.201
   ```
   Linux hosts support only `maui-android` (`net10.0-android`). macOS hosts evaluate `net10.0-android`, `net10.0-ios` and `net10.0-maccatalyst`. Windows hosts evaluate all four TFMs (`net10.0-android`, `net10.0-ios`, `net10.0-maccatalyst`, `net10.0-windows10.0.19041.0`).
3. **Native SQLite artifacts.** Because the sample references projects directly rather than NuGet packages, stage the native SQLite library (`qedge_sqlite3`, or `qedge_sqlcipher` for `-c Cipher`) under `foundation/native/artifacts/<rid>/` before running. Follow [Building the native library](../../native/README.md) (`fetch-sources.ps1`, then `build-windows.ps1`, `build-android.sh`, or `build-apple.sh`).
4. **Platform SDKs:**
   - **Android:** JDK 17+, Android SDK API 35/36, platform tools (`adb`), and an `arm64-v8a` or `x86_64` device or emulator running Android 7.0 (API 24) or newer. (`armeabi-v7a` supports SQLite, embeddings and ingestion, but chat fails startup with `7004` because ONNX Runtime GenAI ships `arm64-v8a` and `x86_64` only.)
   - **Windows:** Windows 10 version 1809 (`10.0.17763.0`) or newer with the Windows App SDK prerequisites (`maui-windows`). The project sets `WindowsPackageType=None` (unpackaged WinUI 3), so no MSIX signing certificate is required.
   - **iOS and Mac Catalyst:** macOS with Xcode matching the `.NET 10` Apple workload (`iOS 15.4+`, `Mac Catalyst 15.4+`). Intel macOS (`osx-x64`) cannot run ONNX Runtime (`5006`), though `maccatalyst-x64` runs in CI on simulator/Catalyst slices.

## Permissions, signing and model storage

- **Android (`Platforms/Android/AndroidManifest.xml`):** Declares `INTERNET` and `ACCESS_NETWORK_STATE` for explicit model downloads and the Wi-Fi connectivity check. ONNX Runtime GenAI `0.15.2` emits build warning `XA0141` (`libmat.so` 4 KB page alignment); the sample keeps it visible via `WarningsNotAsErrors`.
- **iOS (`Platforms/iOS/Entitlements.plist`):** Declares `com.apple.developer.kernel.increased-memory-limit` and `com.apple.developer.kernel.extended-virtual-addressing` for physical devices loading multi-gigabyte chat models (requires an Apple Developer provisioning profile with those capabilities enabled). Simulator builds strip `CodesignEntitlements` automatically through the `_QedgeDropSimulatorEntitlements` MSBuild target so unsigned simulator builds succeed without a keychain identity.
- **Mac Catalyst (`Platforms/MacCatalyst/Entitlements.plist`):** Enables `com.apple.security.app-sandbox` and `com.apple.security.network.client`. Picked folders use a security-scoped `NSUrl` across each ingestion or prune call.
- **Database and model paths (`Qavren.Edge.Maui` + `Qavren.Edge.Onnx`):**
  - `sample.db` lives under `FileSystem.AppDataDirectory`.
  - Model bundles live in a no-backup directory (`Context.NoBackupFilesDir/qavren-edge/models` on Android, `Library/Application Support/qavren-edge/models` with `NSURLIsExcludedFromBackupKey` on iOS and Mac Catalyst, `<AppData>/models` on Windows). Each verified bundle writes an atomic `.qavren-model.json` marker; interrupted transfers keep `.part` files for HTTP range resume.
- **Encryption (`-c Cipher`):** `Debug` and `Release` link `Qavren.Edge.Sqlite.Native` (plaintext). Building with `-c Cipher` defines `QEDGE_CIPHER`, swaps in `Qavren.Edge.Sqlite.Native.Cipher`, and stores a generated 32-byte raw key in `SecureStorage` (`SampleKey.cs`). Delete the existing `sample.db` before switching between plaintext and `Cipher` builds on the same device.

## Launch and build commands

Run commands from the repository root.

### Windows (unpackaged WinUI)

Requires a Windows host with the full `maui` workload and `foundation/native/artifacts/win-x64/qedge_sqlite3.dll` staged:

```powershell
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Debug -f net10.0-windows10.0.19041.0
dotnet run --project foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Debug -f net10.0-windows10.0.19041.0
```

> **Verification status on this host:** Build-verified locally on Windows x64 (`0` warnings, `0` errors with SDK `10.0.401` and `maui` workload `10.0.201`), and exercised interactively in CI by `device-tests-windows`. Interactive UI walkthrough steps below remain manual when launching on a desktop or mobile device.

### Android

Requires `foundation/native/artifacts/android-{arm64,x64,arm}/libqedge_sqlite3.so`. To compile and sign the APK without deploying (tested on Windows x64 when only `maui-android` is installed, overriding `TargetFrameworks` if Apple workloads are absent):

```powershell
# Build-only APK check (verified locally on Windows x64, produces app.qavren.edge.sample-Signed.apk)
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Debug -f net10.0-android -p:TargetFrameworks=net10.0-android

# Deploy and launch on a connected Android 24+ device or booted emulator
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -t:Run -c Debug -f net10.0-android
```

To reset app data on Android before a clean-install walkthrough:

```powershell
adb shell pm clear app.qavren.edge.sample
```

### iOS Simulator, iOS Device and Mac Catalyst (macOS host)

Requires macOS with Xcode, Apple MAUI workloads and `foundation/native/artifacts/apple/qedge_sqlite3.xcframework`:

```bash
# Build-only simulator check (exercised in CI by device-tests-ios)
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Debug -f net10.0-ios -r iossimulator-x64

# Launch on a booted Apple Silicon iOS simulator
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -t:Run -c Debug -f net10.0-ios -r iossimulator-arm64

# Build-only Mac Catalyst check (exercised in CI by device-tests-maccatalyst)
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Debug -f net10.0-maccatalyst -r maccatalyst-x64

# Launch Mac Catalyst locally on Apple Silicon
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -t:Run -c Debug -f net10.0-maccatalyst -r maccatalyst-arm64
```

Physical iOS device deployment (`-f net10.0-ios -r ios-arm64`) is build-only unless you supply `-p:CodesignKey` and `-p:CodesignProvision` for a profile carrying the two memory entitlements above.

## Collections and migration layout

`sample.db` runs four startup migrations in [`MauiProgram.cs`](https://github.com/qavren-oss/qavren-edge/blob/main/foundation/samples/Qavren.Edge.Sample/MauiProgram.cs):

| Migration version | Owner | Physical tables | Pages that read or write it |
|---:|---|---|---|
| `1` | `M001_CreateNotes` | `notes`, `notes_vec` | **Notes** (raw SQL + `Knn.QueryAsync`, random 384-d vectors, no ONNX model) |
| `2` | `AddVectorCollectionMigration<string, Note>` | `embedding_notes`, `embedding_notes_vec`, `embedding_notes_fts` | **Search** (top table: vector, keyword-only RRF and hybrid RRF) and **Ask** (RAG retrieval source) |
| `3` and `4` | `AddIngestion(migrationVersion: 3)` | `sample_chunks`, `sample_chunks_vec`, `sample_chunks_fts` (v3); `qedge_ingest_document`, `qedge_ingest_run`, `qedge_ingest_meta` (v4) | **Ingest** (writes and prunes chunks) and **Search** (bottom table: dynamic chunk search) |

The **Ask** tab currently retrieves exclusively from `embedding_notes` (the notes seeded on the **Search** tab). Querying `sample_chunks` from **Ask** arrives once scoped ingestion retrieval lands.

## Fresh app-data walkthrough

Start with an empty app-data directory (`adb shell pm clear app.qavren.edge.sample` on Android, or delete `sample.db` and the `models` folder on desktop).

1. **Cold offline startup and Diagnostics:** Launch the app with Airplane Mode enabled (or network disconnected). Startup runs SQLite migrations `1` through `4` without touching the network. The initial **Diagnostics** tab renders `IEdgeDiagnostics.Report()`, showing the loaded SQLite/sqlite-vec version, unprovisioned model states and `recipeStaleDocuments: pending` for `sample_chunks`.
2. **Create and query a raw vector note (offline):** Switch to **Notes**, enter a title, tap **Add**, then tap **Search**. The page inserts into `notes` and `notes_vec` inside a transaction and runs a `vec0` KNN query offline with no embedding model provisioned. Check **Health** to confirm `user_version 4` and `quick_check: ok`.
3. **Declined and offline outcomes:** Open **Search** and tap **Seed**, or open **Ingest**, pick a file/folder and tap **Ingest**. Because `MiniLmL6V2Int8` is not local, the operation fails before writing ingestion state and prompts to open **Embeddings**. On **Embeddings**, keep `all-minilm-l6-v2-int8` selected and tap **Embed**. The consent dialog displays the model ID, `Apache-2.0` SPDX license, total bytes, estimated download bytes, partial/unverified bytes, free disk space and safety margin:
   - Tap **Decline**: `StatusLabel` reports `Download declined.` Zero HTTP requests run, and **Notes**, **Health**, **Diagnostics** and `Ingest` status/prune calls stay usable.
   - Tap **Approve** while offline: `ProvisionAsync` fails with `ModelDownloadFailed` (`5053`), leaving no `.qavren-model.json` ready marker.
   - **Insufficient space:** When free space minus `FreeDiskMarginBytes` is below `BytesToTransfer` (`!plan.FitsOnDisk`), **Embeddings** reports `Insufficient space.` with the byte breakdown and skips the approval prompt without starting a transfer.
4. **Approve the embedding download:** Reconnect network access, tap **Embed** on **Embeddings**, and tap **Approve**. Progress updates per file (`onnx/model_qint8_arm64.onnx` and `vocab.txt`). If you tap **Cancel** mid-transfer, partial `.part` bytes remain on disk and tapping **Embed** again resumes. Once complete, the page embeds the sample phrase and prints `384` dimensions, latency, the accepted execution provider (`XnnPack`, `CoreMl`, or `Cpu`) and any skipped providers.
5. **Ingest a small document:** Open **Ingest**. Notice `Known outstanding` has moved from `Recipe validation pending...` to `0` once the recipe prepares. On Windows or Mac Catalyst, browse to a folder containing a small `.md`, `.txt`, `.pdf` or `.docx` file; on Android or iOS, tap **Pick files** and choose a document. Leave the budget on `Unlimited` and tap **Ingest**. Inspect `Run Completed`, `ChunksAdded`, `TokensEmbedded` and the `32`-hex `RecipeHash`. Tap **Ingest** a second time on the same input to verify `DocumentsSkipped` increments with `0` `EmbedCalls`.
6. **Search notes and ingested chunks:** Open **Search**. Tap **Seed** to embed and upsert the five household notes into `embedding_notes`, then tap **Search** with `water damage`. The upper list compares `vec0` distance (lower is closer), keyword-only RRF and hybrid RRF (higher is better) on `embedding_notes`. The lower list searches `sample_chunks` with the same query and prints matching document IDs, chunk ordinals, heading breadcrumbs and snippets.
7. **Request a cited answer on Ask:**
   - **Without downloading a chat model:** Open **Ask**, toggle **Extractive** on, keep or enter `what happened after the storm?`, and tap **Ask**. `ExtractiveChatClient` runs through `UseRag()` against `embedding_notes`, returning a numbered answer with `[n]` markers. Tap a highlighted `[1]` span in the answer to inspect its `CitationAnnotation` character offsets, title and snippet alongside the numbered `RagSource` list.
   - **With local LLM generation:** Open **Chat**, review the `Llama32_1BInstructInt4` plan (`1.241 GB`, `LicenseRef-LLAMA-3.2-Community`, Wi-Fi required by `IsTransferPermitted`), tap **Download**, and wait for verification. Return to **Ask**, turn **Extractive** off, and tap **Ask** to stream a model-generated answer with resolved `[n]` citations. On **Chat**, toggle **Simulate a tight device** and restart the app to inspect a full `ChatInsufficientMemory` (`7005`) refusal without exhausting physical RAM.

For error codes and remediations raised by any page, see [Error codes](../../docs/errors.md) and the area guides for [SQLite](../../README.md), [embeddings](../../../embeddings/README.md), [ingestion](../../../ingestion/README.md) and [chat](../../../chat/README.md).
