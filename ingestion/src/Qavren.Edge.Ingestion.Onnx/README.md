# Qavren.Edge.Ingestion.Onnx

The ONNX satellite of `Qavren.Edge.Ingestion`: `AddOnnxIngestion()` wires the embedding
preset's real tokenizer in as the chunk tokenizer (so chunk budgets are counted in the tokens
the model will see) and a throttle over `Qavren.Edge.Onnx`'s resource monitor (so a background
run yields under memory pressure or thermal load).

For a [staged migration](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md#staged-index-migration),
pair `AddOnnxEmbeddings("next", ...)` with `AddOnnxIndexProfile("next")`.
The keyed preset determines the model identity and tokenizer. Approve and
provision it separately. Keep the preceding model available for rollback.
The shared ONNX store can purge other revisions of the same model ID during
provisioning. Keep an independent local copy of the previous assets and use
distinct model IDs for concurrent revisions.

```
dotnet add package Qavren.Edge.Ingestion.Onnx
```

```csharp
builder.UseQavrenEdge(edge => edge
    .AddOnnxEmbeddings()
    .AddVectorStore()
    .AddIngestion(migrationVersion: 10)
    .AddOnnxIngestion());
```

An empty model directory does not block normal startup. Present the
`IEmbeddingModelProvisioner.Plan()` result to the user and call `ProvisionAsync(plan)`
after approval. Retry `RunAsync` on the same pipeline. While the model is missing,
`GetStatusAsync` reports `RecipePending`, and deletion and pruning remain available.
The bridge derives a stable model revision from the manifest, tokenizer and
preprocessing. Pooling and prefix settings must match the preset. A changed
model requires a separate collection even when the width stays the same.
So does a collection made by `1.0.x`, which used a different tokenization:
search and ingestion refuse it with 6009 until it is rebuilt.
If you omit the satellite, supply a tokenizer with `UseChunkTokenizer` and set
`ChunkModelProfile.EmbeddingRevision` yourself.

Sub-project README: [ingestion/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge
