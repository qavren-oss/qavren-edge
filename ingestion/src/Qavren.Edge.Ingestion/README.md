# Qavren.Edge.Ingestion

The document ingestion pipeline of the Qavren.Edge suite (sub-project 3): `AddIngestion()`, the
document model, plain-text, Markdown and opt-in CSV extraction, extensible chunkers, a token budget, xxHash128 content hashing for incremental re-indexing, a
cancellable and checkpointed runner, and the chunk writer into `Qavren.Edge.VectorData`.

```
dotnet add package Qavren.Edge.Ingestion
```

```csharp
builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "notes.db")
    .AddOnnxEmbeddings()
    .AddVectorStore()
    .AddIngestion(migrationVersion: 10)   // claims versions 10 AND 11
    .AddOnnxIngestion());

var pipeline = sp.GetRequiredService<IIngestionPipeline>();
var result = await pipeline.RunAsync(
    IngestionSource.Folder(@"C:\docs", "*.md", recursive: true),
    options: new IngestionRunOptions { Budget = IngestionBudget.Background });
Console.WriteLine($"{result.Outcome}: +{result.ChunksAdded} -{result.ChunksRemoved}");
```

Register `edge.AddCsvExtractor(hasHeader: true)` for comma-separated files.
Auto keeps quoted records intact and counts repeated headers against the
token budget. DOCX outline headings become breadcrumbs with the OpenXml
satellite. Register a thread-safe, synchronous `IChunker` with
`edge.AddChunker(myChunker, ["text/notes"])`. Bump its version whenever its
output changes. See [routing, budgets and reindexing](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md#selecting-a-chunker).

Use stable, well-formed Unicode source and document IDs. Ingestion, pruning
and removal reject unpaired surrogates to prevent collisions when SQLite
encodes the IDs as UTF-8. If an older build received malformed IDs, check
the original source mapping and rebuild affected collections from that source.

Managed collections require an embedding identity. The ONNX bridge derives it.
For external generators, set `o.Model = o.Model with { EmbeddingRevision = "encoder-v3" };`
and change the revision whenever the embedding behavior changes. A missing
or incompatible identity on an existing index raises 6009. Rebuild from source
in a new collection with two unused migration versions. See the
[rebuild example](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md#rebuilding-after-a-model-change).

For online cutover, opt in with `AddIndexMigrations` at one unused version
above existing migrations. Register a keyed `IndexProfile`, supply stable
sources and a known hit to `IngestionIndex.PlanAsync` and `RebuildAsync`.
Hold the `OpenAsync` snapshot until search enumeration ends. Keep the prior
model for rollback. See [staging and recovery](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md#staged-index-migration).

Satellites: `.Pdf` (PdfPig, Apache-2.0, opt-in), `.OpenXml` (DOCX), `.Onnx` (the real tokenizer
and a resource-aware throttle), `.DataIngestion` (the Microsoft.Extensions.DataIngestion shim).
Error codes 6000-6299.

Sub-project README: [ingestion/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge
