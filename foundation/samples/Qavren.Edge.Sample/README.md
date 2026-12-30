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

- **Android (`Platforms/Android/AndroidManifest.xml`):** Declares `INTERNET` and `ACCESS_NETWORK_STATE` for explicit model downloads and the Wi-Fi connectivity check. ONNX Runtime GenAI `0.15.2` emits build warning `XA0141` (`libmat.so` 4 KB page alignment); the sample keeps it visible via `WarningsNotAsErrors`. On a Pixel 10 Pro XL with Android 17, the debuggable build shows a "This app isn't 16 KB compatible" dialog naming `libmat.so` at each launch; choose **OK** and the app runs.
- **iOS (`Platforms/iOS/Entitlements.plist`):** Declares `com.apple.developer.kernel.increased-memory-limit` and `com.apple.developer.kernel.extended-virtual-addressing` for physical devices loading multi-gigabyte chat models (requires an Apple Developer provisioning profile with those capabilities enabled). Simulator builds strip `CodesignEntitlements` automatically through the `_QedgeDropSimulatorEntitlements` MSBuild target so unsigned simulator builds succeed without a keychain identity.
- **Mac Catalyst (`Platforms/MacCatalyst/Entitlements.plist`):** The sandbox permits outbound network connections. **Browse...** opens a folder in place, which requires `com.apple.security.files.user-selected.read-write` for UIKit to return the selection on macOS 27.3. That permission allows changes to selected files. The sample only reads the source folder and holds its security-scoped `NSUrl` during each ingestion or prune call.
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

The `device-tests-windows` CI job runs the test app. Use the [sample walkthrough](#fresh-app-data-walkthrough) to check the WinUI pages. For a separate Windows data directory, build with a new `ApplicationId` and start the resulting executable directly. Clean before changing IDs because incremental builds can reuse the earlier manifest. Confirm the data directory in **Diagnostics** before adding notes or downloading models. Reuse the same ID for restart checks.

```powershell
dotnet clean foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Release -f net10.0-windows10.0.19041.0 -p:BuildProjectReferences=false
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Release -f net10.0-windows10.0.19041.0 -p:ApplicationId=app.qavren.edge.sample.walkthrough
& .\foundation\samples\Qavren.Edge.Sample\bin\Release\net10.0-windows10.0.19041.0\win-x64\Qavren.Edge.Sample.exe
```

### Android

Requires `foundation/native/artifacts/android-{arm64,x64,arm}/libqedge_sqlite3.so`. To compile and sign the APK without deploying (tested on Windows x64 when only `maui-android` is installed, overriding `TargetFrameworks` if Apple workloads are absent):

```powershell
# Build-only APK check (verified locally on Windows x64, produces app.qavren.edge.sample-Signed.apk)
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Debug -f net10.0-android -p:TargetFrameworks=net10.0-android

# Deploy and launch on a connected Android 24+ device or booted emulator
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -t:Run -c Debug -f net10.0-android
```

To check offline reuse after step 4 on an Android emulator, turn on airplane mode and turn off Wi-Fi and mobile data. Force-stop the sample in Android settings, reopen it and tap **Review model and embed** on **Embeddings** with the same preset. Expect `384` dimensions without another download prompt. **Chat** still needs its own approval.

Clearing app data deletes the sample database and downloaded models. For a clean-install walkthrough on a disposable Android target:

```powershell
adb shell pm clear app.qavren.edge.sample
```

### iOS Simulator, iOS Device and Mac Catalyst (macOS host)

Requires macOS with Xcode, Apple MAUI workloads and `foundation/native/artifacts/apple/qedge_sqlite3.xcframework`:

```bash
# Build-only simulator check (exercised in CI by device-tests-ios)
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Release -f net10.0-ios -r iossimulator-x64

# Launch on a booted Apple Silicon iOS simulator
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -t:Run -c Debug -f net10.0-ios -r iossimulator-arm64

# Build-only Mac Catalyst check (exercised in CI by device-tests-maccatalyst)
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -c Release -f net10.0-maccatalyst -r maccatalyst-x64

# Launch Mac Catalyst locally on Apple Silicon
dotnet build foundation/samples/Qavren.Edge.Sample/Qavren.Edge.Sample.csproj -t:Run -c Debug -f net10.0-maccatalyst -r maccatalyst-arm64
```

The iOS and Mac Catalyst app heads each register `SceneDelegate` and declare
one scene in their platform's `Info.plist`. Keep
`__MAUI_DEFAULT_SCENE_CONFIGURATION__` as the configuration name so MAUI
creates the window. To check the bridge on iOS, launch from a stopped
state and open Embeddings. Switch to Settings and back, then open
Diagnostics. Expect one Sleeping event followed by one
Resumed event with zero observer failures. Repeat to check for duplicates.

Physical iOS device deployment (`-f net10.0-ios -r ios-arm64`) is build-only unless you supply `-p:CodesignKey` and `-p:CodesignProvision` for a profile carrying the two memory entitlements above.

## Collections and migration layout

`sample.db` runs four startup migrations in [`MauiProgram.cs`](https://github.com/qavren-oss/qavren-edge/blob/main/foundation/samples/Qavren.Edge.Sample/MauiProgram.cs):

| Migration version | Owner | Physical tables | Pages that read or write it |
|---:|---|---|---|
| `1` | `M001_CreateNotes` | `notes`, `notes_vec` | **Notes** (raw SQL + `Knn.QueryAsync`, random 384-d vectors, no ONNX model) |
| `2` | `AddVectorCollectionMigration<string, Note>` | `embedding_notes`, `embedding_notes_vec`, `embedding_notes_fts` | **Search** (top table: vector, keyword-only RRF and hybrid RRF) |
| `3` and `4` | `AddIngestion(migrationVersion: 3)` | `sample_chunks`, `sample_chunks_vec`, `sample_chunks_fts` (v3); `qedge_ingest_document`, `qedge_ingest_run`, `qedge_ingest_meta` (v4) | **Ingest** (writes and prunes chunks) and **Search** (bottom table) and **Ask** (cited answers) |

The **Ask** tab uses `AddIngestionRetriever` for both chat clients. The **Search** tab keeps its separate notes collection.

Search holds an `IngestionIndex.OpenAsync` snapshot while enumerating chunks.
Ask uses the same logical selection through `AddIngestionRetriever`. This
sample keeps versions 1–4 and leaves generation migrations opt-in.

## Fresh app-data walkthrough

Use a fresh test installation with empty app data. Keep existing databases, keys and model files intact. On Windows, use the separate application ID above.

1. **Cold offline startup and Diagnostics:** Launch the app with Airplane Mode enabled (or network disconnected). Startup runs SQLite migrations `1` through `4` without touching the network. The initial **Diagnostics** tab renders `IEdgeDiagnostics.Report()`, showing the loaded SQLite/sqlite-vec version, unprovisioned model states and `recipeStaleDocuments: pending` for `sample_chunks`.
2. **Create and query a raw vector note (offline):** Switch to **Notes**, enter a title, tap **Add note with a random 384-d vector**, then tap **Nearest 10**. The page inserts into `notes` and `notes_vec` inside a transaction and runs a `vec0` KNN query offline with no embedding model provisioned. Check **Health** to confirm `user_version 4` and `quick_check: ok`.
3. **Declined and offline outcomes:** Open **Search** and tap **Seed sample notes**, or open **Ingest**, pick a file/folder and tap **Ingest**. Because `MiniLmL6V2Int8` is not local, the operation fails before writing ingestion state and prompts to open **Embeddings**. On **Embeddings**, keep `all-minilm-l6-v2-int8` selected and tap **Review model and embed**. The consent dialog displays the model ID, `Apache-2.0` SPDX license, total bytes, estimated download bytes, partial/unverified bytes, free disk space and safety margin:
   - Tap **Decline**: `StatusLabel` reports `Download declined.` Zero HTTP requests run, and **Notes**, **Health**, **Diagnostics** and `Ingest` status/prune calls stay usable.
   - Tap **Approve** while offline: `ProvisionAsync` fails with `ModelDownloadFailed` (`5053`), leaving no `.qavren-model.json` ready marker.
   - **Insufficient space:** When free space minus `FreeDiskMarginBytes` is below `BytesToTransfer` (`!plan.FitsOnDisk`), **Embeddings** reports `Insufficient space.` with the byte breakdown and skips the approval prompt without starting a transfer.
4. **Approve the embedding download:** Reconnect network access, tap **Review model and embed** on **Embeddings**, and tap **Approve**. Progress updates per file (`onnx/model_qint8_arm64.onnx` and `vocab.txt`). If you tap **Cancel**, completed files and resumable `.part` data can remain on disk. Tap **Review model and embed** again to review the remaining transfer. A completed graph can appear as unverified until the full bundle is ready. Once complete, the page embeds the sample phrase and prints `384` dimensions, latency, the accepted execution provider (`XnnPack`, `CoreMl`, or `Cpu`) and any skipped providers.
5. **Ingest a small document:** Open **Ingest**. The status can still show `Recipe validation pending` after provisioning. On Windows or Mac Catalyst, tap **Browse...** to select a folder containing a small `.md`, `.txt`, `.pdf` or `.docx` file; on Android or iOS, tap **Pick files...** and choose a document. Leave the budget on `Unlimited` and tap **Ingest**. After the first successful run, check for `Known outstanding: 0`. Inspect `Run Completed`, `ChunksAdded`, `TokensEmbedded` and the `32`-hex `RecipeHash`. Tap **Ingest** a second time on the same input to verify `DocumentsSkipped` increments with `0` `EmbedCalls`.
6. **Search notes and ingested chunks:** Open **Search**. Tap **Seed sample notes** to embed and upsert the five household notes into `embedding_notes`, then enter `water damage` and tap **Search (vector + keyword + hybrid)**. The upper list compares `vec0` distance (lower is closer), keyword-only RRF and hybrid RRF (higher is better) on `embedding_notes`. On a portrait phone, check that each of the five note titles and all three scores fit on screen. The lower list searches `sample_chunks` with the same query and prints matching document IDs, chunk ordinals, heading breadcrumbs and snippets.
7. **Request a cited answer on Ask.** Check **Context attached** and **Citations resolved**. The first reports whether the pipeline sent a context message. The second counts matching markers, including repeated references. A valid citation can accompany a false claim.
   - **Without downloading a chat model:** Open **Ask**, turn on the **No-LLM floor** switch, ask a question about the document you ingested, and tap **Ask**. `ExtractiveChatClient` runs through `UseRag()` against `sample_chunks`, returning a numbered answer with `[n]` markers. Tap a highlighted `[1]` span in the answer to inspect its `CitationAnnotation` character offsets, title and snippet alongside the numbered `RagSource` list.
   - **With local LLM generation:** Open **Chat**, review the `Llama32_1BInstructInt4` plan (`1.241 GB`, `LicenseRef-LLAMA-3.2-Community`, Wi-Fi required by `IsTransferPermitted`), tap **Download**, and wait for verification. Return to **Ask**, turn off **No-LLM floor**, and tap **Ask** to stream a model-generated answer with resolved `[n]` citations. On **Chat**, toggle **Simulate a tight device** and restart the app to inspect a full `ChatInsufficientMemory` (`7005`) refusal without exhausting physical RAM.

For error codes and remediations raised by any page, see [Error codes](../../docs/errors.md) and the area guides for [SQLite](../../README.md), [embeddings](../../../embeddings/README.md), [ingestion](../../../ingestion/README.md) and [chat](../../../chat/README.md).

### Check the switch labels

With a screen reader or UI Automation, check that the two switches on **Diagnostics** announce **Profile CoreML compute plan** and **Include row counts in diagnostics**. On **Chat**, check for **Simulate a tight device**. On **Ask**, check for **Use extractive answers without a chat model**. Verify the announced state changes when toggled.

### Checking structured passages

Ingest a DOCX containing a heading followed by a paragraph. Search for the
paragraph and check the source title against its heading path. CSV remains
plain in this sample. To use logical records, add `.AddCsvExtractor(hasHeader: true)`
to the ingestion builder for a corpus whose first row names the columns.
