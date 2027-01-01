# Getting started

Two packages get you a database; the rest of the chain is added as you need
it.

```
dotnet add package Qavren.Edge
dotnet add package Qavren.Edge.Maui
```

Add the packages the chain below needs as you go: `Qavren.Edge.Embeddings.Onnx`,
`Qavren.Edge.VectorData`, `Qavren.Edge.Ingestion` (with `.Onnx`, `.Pdf`,
`.OpenXml`, `.Rag`, `.DataIngestion`), `Qavren.Edge.Chat.Onnx`, `Qavren.Edge.Rag`.
`Qavren.Edge.Ingestion.DataIngestion` is prerelease only regardless of the
suite's own version — for suite version `X.Y.Z`, add it with `--version X.Y.Z-preview`.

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

## Upgrading from first-use downloads

If you relied on the first embedding call to fetch model files, add an approval
step before ingestion, string-based vector writes or search. SQLite can open
without a model. A verified local copy or trusted bundled source works offline.
For a missing model, use the application's own consent dialog in place of
`ConfirmDownloadAsync`. Show the model identity, SPDX license, total and estimated
remaining bytes, disk margin and available space when known.

```csharp
var models = services.GetRequiredService<IEmbeddingModelProvisioner>();
var plan = models.Plan();
if (!plan.IsProvisioned)
{
    if (!plan.FitsOnDisk || !await ConfirmDownloadAsync(plan)) return;
    await models.ProvisionAsync(plan, progress, cancellationToken);
}
```

Use the generator's DI key for named models. A changed manifest requires a
fresh plan. Cancellation can leave resumable files. Retry on the same host
after approval. If the user declines, leave the transfer unstarted. Status
and deletion still work. Check `RecipePending` before interpreting recipe
counts. Leave explicit startup checks and warm-ups off for offline-first startup.

Chat requires a separate decision through `IChatModelProvisioner`:

```csharp
var chatModels = services.GetRequiredService<IChatModelProvisioner>();
var chatPlan = chatModels.Plan();
if (!chatPlan.Provisioned)
{
    if (!chatPlan.FitsOnDisk || !await ConfirmChatDownloadAsync(chatPlan)) return;
    await chatModels.ProvisionAsync(progress, cancellationToken);
}
```

Both provisioners use foreground transfers. After interruption, refresh the
plan and ask before retrying. An HTTP server can ignore a range request and
send the entire file, so the estimate can be low. A chat-only app using
HTTP must register `AddHuggingFaceModelSource()` or its own source.
The [foreground replay](benchmarks.md#foreground-transfer-replay) measures
the cost of restarting a file.

Applications using low-level `AddOnnxModel` directly can set
`OnnxSessionOptions.LocalOnly` to restrict session acquisition to local files.

## Upgrading an existing index

A populated collection created before embedding identities were recorded
requires a rebuild from source into a separate collection. Reserve two new
migration versions, bind the collection to its generator and verify failed
counts and expected hits before selecting it for queries. The same procedure
applies when the embedding model or its tokenization changes, as it did after
`1.0.x`. Equal dimensions do not establish
compatibility. See the [rebuild example](../../ingestion/README.md#rebuilding-after-a-model-change)
and the full [upgrade guide](upgrading.md).

## Index and ask

Index the corpus once, then again whenever it changes. A re-run over an
unchanged corpus checks each document without re-embedding its chunks.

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

For a complete runnable app demonstrating explicit provisioning, ingestion,
hybrid search, encryption and cited RAG, see the
[MAUI sample guide](../../foundation/samples/Qavren.Edge.Sample/README.md).
