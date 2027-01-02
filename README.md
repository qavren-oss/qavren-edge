# Qavren.Edge

[![NuGet](https://img.shields.io/nuget/v/Qavren.Edge?label=Qavren.Edge)](https://www.nuget.org/packages/Qavren.Edge)
[![CI](https://github.com/qavren-oss/qavren-edge/actions/workflows/ci.yml/badge.svg)](https://github.com/qavren-oss/qavren-edge/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Docs](https://img.shields.io/badge/docs-edge.qavrensolutions.com-blue)](https://edge.qavrensolutions.com)

On-device data and AI for .NET MAUI and .NET 10: **SQLite with `sqlite-vec`**,
**ONNX Runtime embeddings**, a **`Microsoft.Extensions.VectorData` store**,
**document ingestion**, and **local chat with retrieval-augmented generation**.
Everything runs in-process on the device. Application data stays local.
The high-level embedding and chat APIs fetch model files only when the app
explicitly provisions them. Low-level
`AddOnnxModel` registrations have their own source and `LocalOnly` policy.

Wired the way the rest of your app already is: `Microsoft.Extensions.*`
dependency injection, options, logging and hosting abstractions, plus the
`Microsoft.Extensions.AI` and `Microsoft.Extensions.VectorData` abstractions
where a standard one exists. No framework, no base classes.

## What you get

- **SQLite, batteries included.** The suite's own native build of SQLite with
  `sqlite-vec` compiled in (plain, or SQLCipher for encryption at rest),
  pragma-tuned connections, versioned migrations, and helpers for KNN and FTS5.
  Microsoft.Data.Sqlite, EF Core Sqlite, sqlite-net-pcl and Dapper work
  unchanged on top of it.
- **Embeddings on the device.** A `Microsoft.Extensions.AI`
  `IEmbeddingGenerator` over ONNX Runtime with presets that pin model hashes.
- **A vector store you can query like any other.** A
  `Microsoft.Extensions.VectorData` `VectorStore` over `vec0` and FTS5, with
  hybrid search fused by reciprocal rank fusion and LINQ filters pushed into SQL.
- **Ingestion that re-runs cheaply.** Plain text, Markdown, PDF and DOCX
  extractors, heading-aware and token-window chunkers, content hashing so an
  unchanged corpus costs one read per file, and a cancellable, checkpointed
  runner that yields under memory or thermal pressure.
- **Chat with citations.** A `Microsoft.Extensions.AI` `IChatClient` over ONNX
  Runtime GenAI with a memory budget sized from the KV cache, thermally paced
  streaming, and a RAG recipe that returns `[n]` citations as
  `CitationAnnotation` spans over the answer.
- **Failures you can act on.** Every exception carries a numbered code with a
  documented remediation, detected at startup rather than as a
  `DllNotFoundException` later.

## Install

```
dotnet add package Qavren.Edge          # hosting core + SQLite + the native library
dotnet add package Qavren.Edge.Maui     # MAUI lifecycle bridge and app paths
```

Add what you use:

```
dotnet add package Qavren.Edge.Embeddings.Onnx    # embeddings (pulls Qavren.Edge.Onnx)
dotnet add package Qavren.Edge.VectorData         # the vector store
dotnet add package Qavren.Edge.Ingestion          # ingestion core
dotnet add package Qavren.Edge.Ingestion.Onnx     # real tokenizer + resource-aware throttle
dotnet add package Qavren.Edge.Ingestion.Pdf      # PDF (PdfPig, Apache-2.0, opt-in)
dotnet add package Qavren.Edge.Ingestion.OpenXml  # DOCX
dotnet add package Qavren.Edge.Ingestion.Ocr      # photos and scanned PDFs, OS recognizers
dotnet add package Qavren.Edge.Ingestion.Rag      # scoped chunk retrieval
dotnet add package Qavren.Edge.Chat.Onnx          # local chat over ONNX Runtime GenAI
dotnet add package Qavren.Edge.Rag                # retrieval-augmented generation recipe
```

Encryption at rest: replace `Qavren.Edge.Sqlite.Native` with
`Qavren.Edge.Sqlite.Native.Cipher` and call `UseSqliteNativeCipher()`.
Referencing both native packages is a configuration error reported at startup.

`Qavren.Edge.Ingestion.DataIngestion` is the one package that stays prerelease
regardless of the suite's own version (it shims a prerelease Microsoft
package). For suite version `X.Y.Z`, install it with
`dotnet add package Qavren.Edge.Ingestion.DataIngestion --version X.Y.Z-preview`.

## Quick start

The whole stack, composed once in `MauiProgram.cs`. Outside MAUI the same
chain hangs off `services.AddQavrenEdge(edge => ...)`.

```csharp
using Qavren.Edge.Ingestion.Rag;

builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "notes.db")
    .AddOnnxEmbeddings(o => o.Preset = EmbeddingPresets.MiniLmL6V2Int8)
    .AddVectorStore()
    .AddIngestion(migrationVersion: 10)          // claims versions 10 and 11
    .AddOnnxIngestion()                          // tokenizer + throttle
    .AddPdfExtractor()                           // optional
    .AddOnnxChat(ChatPresets.Qwen3_600MInt4,     // there is no default preset
                 pipeline: chat => chat.UseRag())
    .AddIngestionRetriever("chunks"));
```

`AddIngestion` claims two consecutive migration versions, `N` for the
collection and `N + 1` for the state tables it owns.

With `AddOnnxEmbeddings`, startup, embedding generation, vector writes and
ingestion use local files. Before the first model-dependent call, present
the plan and ask the user to approve any download.

```csharp
var provisioner = services.GetRequiredService<IEmbeddingModelProvisioner>();
var plan = provisioner.Plan();

if (!plan.IsProvisioned)
{
    // ConfirmDownloadAsync is the app's consent dialog.
    if (!plan.FitsOnDisk || !await ConfirmDownloadAsync(plan)) return;
    await provisioner.ProvisionAsync(plan);
}
```

The same host can use the model immediately after provisioning. If the user
declines or the model is missing, SQLite and model-independent status operations
remain available. Embedding-dependent calls report `ModelNotProvisioned`.
An existing index with an unknown or different embedding identity needs
a [separate rebuild](ingestion/README.md#rebuilding-after-a-model-change).
Named embedding registrations use the keyed `IEmbeddingModelProvisioner`.
Chat approval is separate and uses `IChatModelProvisioner`.

`Qavren.Edge.Ingestion.Rag` resolves the registered collection and its query
generator on each turn. For typed records use `AddVectorStoreRetriever`.
To restrict a turn, supply the exact IDs used during ingestion.

```csharp
var turn = new ChatOptions().SetRetrievalScope(new RetrievalScope(
    documents: [new ScopedDocument("manuals", "warranty.md")]));
var answerForDocument = await services.GetRequiredService<IChatClient>()
    .GetResponseAsync("What is covered?", turn, cancellationToken);
```

For mandatory selection, add `.AddEdgeRag(o => o.RequireScope = true)`
to the registration and supply a scope on every turn. The application
authorizes IDs and keeps chat history separate across access domains.

Index the corpus once, then again whenever it changes. A re-run over an
unchanged corpus costs one sequential read per document and nothing else:

```csharp
var pipeline = services.GetRequiredService<IIngestionPipeline>();

var run = await pipeline.RunAsync(
    IngestionSource.Folder(@"C:\docs", "*.md", recursive: true),
    options: new IngestionRunOptions { Budget = IngestionBudget.Background });

Console.WriteLine($"{run.Outcome}: +{run.ChunksAdded} -{run.ChunksRemoved} ({run.DocumentsSkipped} skipped)");
```

Then ask, streamed, with citations. Citations arrive once, on the final
metadata update, and their spans index the accumulated answer rather than any
single update, so accumulate first and slice your own buffer:

```csharp
var chat = services.GetRequiredService<IChatClient>();
var answer = new StringBuilder();

await foreach (var update in chat.GetStreamingResponseAsync("what does the warranty cover?"))
{
    Console.Write(update.Text);
    answer.Append(update.Text);

    foreach (var citation in update.Contents.SelectMany(c => c.Annotations ?? [])
                                            .OfType<CitationAnnotation>())
    foreach (var region in (citation.AnnotatedRegions ?? []).OfType<TextSpanAnnotatedRegion>())
    {
        // StartIndex/EndIndex are int? on the MEAI surface this suite pins.
        if (region.StartIndex is not { } start || region.EndIndex is not { } end) continue;
        Console.WriteLine($"\n[{citation.Title}] {citation.Url} -> {answer.ToString(start, end - start)}");
    }
}
```

Search with no model in the loop is the vector store on its own:
`GetCollection<TKey, TRecord>` or `GetDynamicCollection`, then `SearchAsync`
(a `vec0` distance, lower is better) or `HybridSearchAsync` (an RRF score,
higher is better).

## Packages

Dependencies point strictly downward: a native library or host seam at the
bottom, a managed surface over it, and recipes that compose public surface
only. The ingestion satellites reference their core package and nothing else
crosses sideways.

| Package | TFMs | Purpose | Third-party dependencies |
|---|---|---|---|
| `Qavren.Edge` | `net10.0`, `net10.0-ios` | One-line install: Core + Sqlite + the plain native library | |
| `Qavren.Edge.Core` | `net10.0` | `AddQavrenEdge()`, host, lifecycle hub, paths, diagnostics, exceptions | `Microsoft.Extensions.*` DI, Logging, Hosting abstractions, Options |
| `Qavren.Edge.Maui` | `net10.0-android`, `-ios`, `-maccatalyst`, `-windows10.0.19041.0` | `UseQavrenEdge()`, platform lifecycle bridge, `FileSystem`-backed paths | `Microsoft.Maui.Controls` |
| `Qavren.Edge.Sqlite` | `net10.0` | `AddSqlite()`, `IEdgeDatabase`, migrations, vec and FTS helpers | `Microsoft.Data.Sqlite.Core` |
| `Qavren.Edge.Sqlite.Provider` | `net10.0`, `net10.0-ios` | The generated SQLitePCLRaw provider for the suite's native library | `SQLitePCLRaw.core` |
| `Qavren.Edge.Sqlite.Native` | `net10.0`, `net10.0-ios` | `UseSqliteNative()`; one native per RID with `sqlite-vec` compiled in | none; built in this repository |
| `Qavren.Edge.Sqlite.Native.Cipher` | `net10.0`, `net10.0-ios` | `UseSqliteNativeCipher()`; SQLCipher + libtomcrypt | none; built in this repository |
| `Qavren.Edge.Onnx` | `net10.0`, `net10.0-android`, `-ios`, `-maccatalyst` | `AddOnnx()`: session factory, execution-provider policy, consent-gated model provisioning, resource monitor | `Microsoft.ML.OnnxRuntime` 1.30.0 |
| `Qavren.Edge.Embeddings.Onnx` | same four | `AddOnnxEmbeddings()`, `IEmbeddingGenerator`, `EmbeddingPresets`, `IEdgeTokenizer` | `Microsoft.ML.Tokenizers` 2.0.1, `Microsoft.Extensions.AI` 10.11.1 |
| `Qavren.Edge.VectorData` | `net10.0` | `AddVectorStore()`; a `VectorStore` over `vec0` + FTS5 with reciprocal rank fusion | `Microsoft.Extensions.VectorData.Abstractions` 10.11.1 |
| `Qavren.Edge.Ingestion` | `net10.0` | `AddIngestion()`: document model, text and Markdown extractors, three chunkers, token budget, content hashing, incremental diff, runner | `Markdig` 1.6.0, `System.IO.Hashing`, `Microsoft.ML.Tokenizers` 2.0.1 |
| `Qavren.Edge.Ingestion.Pdf` | `net10.0` | `AddPdfExtractor()`; page-at-a-time, stream-only | `PdfPig` 0.1.16 (**Apache-2.0**, which is why this is opt-in) |
| `Qavren.Edge.Ingestion.OpenXml` | `net10.0` | `AddDocxExtractor()` | `DocumentFormat.OpenXml` 3.5.1 (MIT; separate for size) |
| `Qavren.Edge.Ingestion.Ocr` | `net10.0-android`, `-ios`, `-maccatalyst`, `-windows10.0.19041.0` | `AddPlatformOcr()`: Apple Vision and Windows OCR, and PDF page rendering on all four. Android apps supply the recognizer | none |
| `Qavren.Edge.Ingestion.Onnx` | `net10.0` | `AddOnnxIngestion()`: the embedding preset's tokenizer as the chunk tokenizer, a throttle over the resource monitor | none new |
| `Qavren.Edge.Ingestion.Rag` | `net10.0` | Scoped retrieval and citations for ingested chunks | `Qavren.Edge.Ingestion`, `Qavren.Edge.Rag` |
| `Qavren.Edge.Ingestion.DataIngestion` | `net10.0` | The `Microsoft.Extensions.DataIngestion` shim, both directions. Prerelease only | `Microsoft.Extensions.DataIngestion.Abstractions` 10.10.0-preview |
| `Qavren.Edge.Chat.Onnx` | `net10.0`, `net10.0-android`, `-ios`, `-maccatalyst` | `AddOnnxChat()`: an `IChatClient` over ONNX Runtime GenAI, KV-cache-aware memory budget, consent-gated provisioning, thermally paced streaming | `Microsoft.ML.OnnxRuntimeGenAI` 0.15.2, `Microsoft.Extensions.AI` 10.11.1 |
| `Qavren.Edge.Rag` | `net10.0` | `UseRag()`, `AddVectorStoreRetriever()`, numbered context under a token budget, `[n]` citations, `ExtractiveChatClient` | `Microsoft.Extensions.AI` 10.11.1, `Microsoft.Extensions.VectorData.Abstractions` 10.11.1 |

`Qavren.Edge.Chat.Onnx` has no Windows platform TFM on purpose: ONNX Runtime
GenAI ships no Windows platform managed asset, so a Windows app binds the
`net10.0` build and takes `runtimes/win-x64` or `win-arm64` by RID, exactly as
`Qavren.Edge.Sqlite` is consumed.

## Supported platforms

Managed-only packages (`Qavren.Edge.Core`, `Qavren.Edge.Sqlite`,
`Qavren.Edge.VectorData`, `Qavren.Edge.Ingestion` with external generators,
`Qavren.Edge.Ingestion.Rag` and
`Qavren.Edge.Rag`) target `net10.0`. Every OS floor below comes from the shipped
native assets an app adopts, not a framework ceiling this suite chose.

| Adopting | Android | iOS / Mac Catalyst | Why |
|---|---|---|---|
| SQLite and hosting only | 21 (`arm64-v8a`, `x86_64`, `armeabi-v7a`) | 15.0 | The MAUI SDK defaults and `foundation/native` builds |
| + ONNX embeddings (`Onnx`, `Embeddings.Onnx`, `Ingestion.Onnx`) | **24** (`arm64-v8a`, `x86_64`, `armeabi-v7a`) | **15.1** | ONNX Runtime 1.30.0's AAR and xcframework floors |
| + ONNX chat (`Chat.Onnx`) | **24** (`arm64-v8a`, `x86_64` only) | **15.4** | ONNX Runtime GenAI's managed asset targets iOS 15.4; Mac Catalyst inherits that xcframework slice |

For plain .NET 10, native SQLite (`Qavren.Edge.Sqlite.Native` and `.Cipher`)
ships for `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64` and
`osx-x64`. `Qavren.Edge.Maui` targets `net10.0-windows10.0.19041.0` alongside
the three mobile TFMs (the sample sets `SupportedOSPlatformVersion` `10.0.17763.0`
on Windows). `osx-x64` is unsupported for anything that loads ONNX Runtime,
which ships no `osx-x64` native; `Qavren.Edge.Onnx` reports
`OnnxUnsupportedRuntime` (5006) at startup instead of failing later, while
SQLite-only and external-generator workloads still run on Intel macOS. Chat ships
only `arm64-v8a` and `x86_64` on Android, so an `armeabi-v7a` device gets
SQLite, embeddings, vector search and ingestion and is told at startup that chat
is unavailable with `ChatUnsupportedRuntime` (7004).

## Provisioning on-device embeddings

The read-only embedding plan includes the model
manifest and SPDX licence, total and estimated remaining bytes, partial and
unverified files, free space when available, and the configured safety margin.
`ProvisionAsync` rechecks the approved manifest, download policy, and disk
space before moving bytes. Bundled or verified local model files also work
offline. The embedding approval does not authorize chat downloads.

## On-device chat: what to expect

- **Nothing downloads implicitly.** `IChatModelProvisioner.Plan()` reports the
  byte count and the SPDX licence of a preset so you can show a consent screen;
  only `ProvisionAsync` moves bytes. Model files are verified against pinned
  SHA-256 digests:

  ```csharp
  var chatModels = services.GetRequiredService<IChatModelProvisioner>();
  var chatPlan = chatModels.Plan();
  if (!chatPlan.Provisioned)
  {
      if (!chatPlan.FitsOnDisk || !await ConfirmChatDownloadAsync(chatPlan)) return;
      await chatModels.ProvisionAsync(progress, cancellationToken);
  }
  ```
- **Memory is the constraint, not throughput.** The context window is sized
  from a KV-cache-aware budget and steps down on small devices. The smaller
  download is not the cheaper resident model: `Qwen3_600MInt4` is 495 MB on
  disk but costs 112 KiB of KV cache per token; `Llama32_1BInstructInt4` is
  1.24 GB but 32 KiB per token.
- **Turns serialise.** The GenAI C API is not thread safe, so one gate per
  model orders turns; a fifth queued turn is refused with `ChatBusy` (7105).
  Streaming is thermally paced and terminates cooperatively under memory
  pressure or app suspension.
- **iOS needs two entitlements in your app** for a multi-gigabyte model:
  `com.apple.developer.kernel.increased-memory-limit` and
  `com.apple.developer.kernel.extended-virtual-addressing`. They are plist
  lines in the consuming app, not code in these packages. The sample app shows
  the wiring.
- **Android cost.** Adding chat adds a 21.5 MB AAR whose `libmat.so` is
  32.7 MB per ABI. ONNX Runtime GenAI 0.15.2 emits `warning XA0141` (16 KB page
  alignment for Android 16) on that library; it does not fail the build and
  chat runs on Android 16 devices. The fix is an upstream re-link.

## Error codes

Every `EdgeException` sets `HelpLink` into
[`foundation/docs/errors.md`](foundation/docs/errors.md), keyed on the numeric
code. Ranges never overlap and are never reused:

| Range | Packages |
|---|---|
| 1001-4999 | `Core`, `Sqlite` |
| 5000-5299 | `Onnx`, `Embeddings.Onnx`, `VectorData` |
| 6000-6299 | `Ingestion` and its satellites |
| 7000-7299 | `Chat.Onnx`, `Rag` |

## Documentation

The full documentation site, including the API reference, is at
[edge.qavrensolutions.com](https://edge.qavrensolutions.com).

| Area | README | Design records |
|---|---|---|
| Hosting core and SQLite | [`foundation/README.md`](foundation/README.md) | [`foundation/docs/adr/`](foundation/docs/adr/) |
| Embeddings and the vector store | [`embeddings/README.md`](embeddings/README.md) | [`embeddings/docs/adr/`](embeddings/docs/adr/) |
| Ingestion | [`ingestion/README.md`](ingestion/README.md) | [`ingestion/docs/adr/`](ingestion/docs/adr/) |
| Chat and RAG | [`chat/README.md`](chat/README.md) | [`chat/docs/adr/`](chat/docs/adr/) |

Every package also carries its own README, shown on nuget.org. A sample MAUI
app with diagnostics, notes, embeddings, ingest, search, chat, ask, health and
encryption pages lives in
[`foundation/samples/Qavren.Edge.Sample/`](foundation/samples/Qavren.Edge.Sample/README.md).
Upgrade instructions for `1.0.x` consumers are in
[`docs/site/upgrading.md`](docs/site/upgrading.md).

## Building from source

```
dotnet build QavrenEdge.slnx -c Release
```

The managed build needs no native artifacts. The solution holds MAUI projects,
so install the workloads first (`dotnet workload install maui --version 10.0.201`);
the full solution builds on Windows or macOS only (NETSDK1147 on Linux). A project
with a net10.0 target builds without the workloads with `-p:TargetFrameworks=net10.0`. Running the SQLite tests needs the
native library for your host; see
[`foundation/native/README.md`](foundation/native/README.md). Maintainer
notes, including how releases are cut, are in
[`docs/maintainers.md`](docs/maintainers.md).

## Versioning

Versions come from git tags; there is no version in any project file. The
suite follows semantic versioning: a breaking change to the public API waits
for the next major version, and packs are validated against the 1.0.0
package-validation baseline. Every GitHub release ships the packages, the native
library archives, an SPDX SBOM and SHA-256 checksums. See the
[documentation site](https://edge.qavrensolutions.com) and the
[benchmark suite](https://edge.qavrensolutions.com/benchmarks.html).

## Licence

MIT. See [`LICENSE`](LICENSE). `Qavren.Edge.Ingestion.Pdf` is the one package
whose dependency is not MIT: PdfPig is Apache-2.0, which is why that extractor
is a separate, opt-in package. See
[`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).

Qavren.Edge is a Qavren Solutions LLC project.
