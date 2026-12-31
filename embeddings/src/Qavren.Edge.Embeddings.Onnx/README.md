# Qavren.Edge.Embeddings.Onnx

On-device text embeddings as a `Microsoft.Extensions.AI` `IEmbeddingGenerator<string, Embedding<float>>`,
over ONNX Runtime and `Microsoft.ML.Tokenizers`. Presets carry pinned model hashes;
`EmbeddingPresets.MiniLmL6V2Int8` is the 384-dimension default.

```
dotnet add package Qavren.Edge.Embeddings.Onnx
```

```csharp
builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "notes.db")
    .AddOnnxEmbeddings(o => o.Preset = EmbeddingPresets.MiniLmL6V2Int8));

var embed = sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
var provisioner = sp.GetRequiredService<IEmbeddingModelProvisioner>();
var plan = provisioner.Plan();
if (!plan.IsProvisioned)
{
    // ConfirmDownloadAsync is the app's consent dialog.
    if (!plan.FitsOnDisk || !await ConfirmDownloadAsync(plan)) return;
    await provisioner.ProvisionAsync(plan);
}

var vector = (await embed.GenerateAsync(["roof leak above the kitchen"]))[0].Vector;
```

`Qavren.Edge.VectorData` resolves this generator from the container and fills any record
property whose vector source is a `string`, so most apps never call it directly.
That first vector generation still requires the explicit provisioning step above.

Token ids match the Hugging Face tokenizer of each preset, with or without
`InvariantGlobalization`. Vectors made by `1.0.x` used a different tokenization
and cannot be mixed with new ones. Re-embed any vectors you store yourself.
See [upgrading](https://github.com/qavren-oss/qavren-edge/blob/main/docs/site/upgrading.md#5-token-ids-now-match-the-reference-tokenizer).

Sub-project README: [embeddings/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/embeddings/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge
