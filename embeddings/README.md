# Qavren.Edge — embeddings + vector store

`Qavren.Edge.Onnx`, `Qavren.Edge.Embeddings.Onnx` and `Qavren.Edge.VectorData` —
ONNX Runtime hosting, a `Microsoft.Extensions.AI` embedding generator, and a
clean-room `Microsoft.Extensions.VectorData` provider over `vec0` + FTS5 with
reciprocal rank fusion, composed on top of the `Qavren.Edge` foundation
(`foundation/`).

## The four calls

```csharp
builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "notes.db")
    .AddOnnxEmbeddings(o => o.Preset = EmbeddingPresets.MiniLmL6V2Int8)
    .AddVectorStore()
    .AddVectorCollectionMigration<string, Note>(version: 1, "notes"));
```

```csharp
public sealed class Note
{
    [VectorStoreKey] public string Key { get; set; } = "";
    [VectorStoreData(IsIndexed = true)] public string? Tag { get; set; }
    [VectorStoreData(IsFullTextIndexed = true)] public string Title { get; set; } = "";
    [VectorStoreData(IsFullTextIndexed = true)] public string Body { get; set; } = "";
    [VectorStoreVector(384, DistanceFunction = DistanceFunction.CosineDistance)]
    public string? Embedding => Body;          // string source -> the generator fills it
}

// First complete the explicit provisioning step below if the model is unavailable locally.
var notes = store.GetCollection<string, Note>("notes");
await notes.UpsertAsync(new Note { Key = "n1", Title = "Roof leak", Body = "…" });
var options = new EdgeHybridSearchOptions<Note> { AdditionalProperty = n => n.Title };
await foreach (var hit in notes.HybridSearchAsync("water damage", ["roof", "leak"], top: 10, options))
    Console.WriteLine($"{hit.Record.Title} {hit.Score:F4}");
```

`AddOnnxEmbeddings` calls `AddOnnx()` for you; it is idempotent. Nothing above
hands the store a generator explicitly — `AddVectorStore`'s factory resolves
the registered `IEmbeddingGenerator` from the container at collection-resolve
time and uses it wherever a `Note` property's vector source is a `string`
rather than a pre-computed embedding.

## Explicit model provisioning

`AddOnnxEmbeddings` uses local-only tokenizer and session resolution. Registering
the generator does not download a model, and a first embedding, vector write,
or ingestion run fails locally if the model is absent. Before model-dependent
work, show the plan and ask the user to approve the transfer.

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

After approval, the same running host can generate embeddings and ingest
documents without a restart. If the model is bundled or already verified on
disk, it resolves locally while offline. A named `AddOnnxEmbeddings` call has
a keyed `IEmbeddingModelProvisioner`. Use `GetRequiredKeyedService<IEmbeddingModelProvisioner>(name)`
with the same name as the generator. Reuse the plan only for that manifest.
A changed revision or file digest requires a new plan and approval.

`ProvisionModelAtStartup` requires the verified marker to exist. Both
`WarmUpEmbeddingsAtStartup` and `WarmUpSessionAtStartup` for embedding models
use local sources and fail startup when those sources cannot supply the model.
Leave these opt-ins off when the app must open SQLite before approval.

## Supported platforms

**Minimum OS versions: Android 24, iOS 15.1, Mac Catalyst 15.1.** These are
ONNX Runtime's own native floors (`default_full_aar_build_settings.json` and
`default_full_apple_framework_build_settings.json`), not a number Qavren
chose — see ADR 0008. They are higher than the foundation package's own
minimums (Android 21, iOS/Mac Catalyst 15.0); an app that adds embeddings
raises its effective floor to match.

**Mac Catalyst is proven in CI as x64 only.** `ci.yml` runs
`device-tests-maccatalyst` and `device-tests-ios` on `macos-15-intel` with
`-r maccatalyst-x64` / `-r iossimulator-x64`. A green lane there proves the
`maccatalyst-x64` RID-graph resolution and exercises the x86_64 slices — it
says nothing about `maccatalyst-arm64` or a real device. A manual arm64 run
on the Mac Mini is the only additional evidence, and it is recorded in the
project vault, not re-derived here.

**`osx-x64` (Intel macOS) is unsupported, not merely untested.** ONNX Runtime
1.30.0 ships no `osx-x64` native at all (verified: its `runtimes/` directory
holds `osx-arm64` only). `Qavren.Edge.Onnx` detects this at startup and
raises `OnnxUnsupportedRuntime` (error 5006) naming the RID, rather than
letting the failure surface later as a `DllNotFoundException` on first embed
call.

## Tokenization

All presets share one WordPiece vocabulary and one set of tokenizer settings.
`Microsoft.ML.Tokenizers` does the WordPiece step. The text cleaning and word
splitting before it are this package's own (`BertTextNormalizer`), because the
defaults of version 2.0.1 give other ids than the Hugging Face tokenizer.
`WordPieceReference` holds the inputs and reference ids the tests compare.

Accents are stripped from a built-in table, not `string.Normalize`, which does
nothing for non-ASCII text under `InvariantGlobalization`. Regenerate the table
with `embeddings/tools/bert-decompositions/generate.py`. A change to any id
changes stored vectors, so it needs a new embedding revision. See
[upgrading](https://github.com/qavren-oss/qavren-edge/blob/main/docs/site/upgrading.md#5-token-ids-now-match-the-reference-tokenizer).

## Packaging

**Bundle `MiniLmL6V2Int8` (23 MB) if you bundle a model at all. Download
everything larger.** The size ceilings that drive this, none of them
estimated:

| Platform | Limit | What it means here |
|---|---|---|
| Google Play, AAB base module | 500 MB compressed download | `BgeSmallEnV15` at 133 MB fits with room; two bundled presets does not leave much |
| Google Play, legacy APK | 100 MB | `BgeSmallEnV15` (133 MB) does **not** fit — ship an AAB, or download the model |
| Google Play, any delivery | large-download notice above ~200 MB | a bundled 133 MB model plus the app pushes into the band where users see a warning |
| iOS, cellular install | user is prompted above ~200 MB | a bundled fp32 preset can push an otherwise-small app across this |
| iOS / Mac Catalyst, executable `__TEXT` | **80 MB**, no workaround | ORT's xcframework is a static library force-loaded (`ForceLoad=True`) into the app binary, so its selected slice counts against this cap directly; the model file itself does not, since it is a resource, not code |

On the APK path, trim `$(AndroidSupportedAbis)` to the ABIs you actually
ship — leave the AAB path's ABI set alone; Play already splits it per device.

A trimmed Apple app gets two `IL2104` warnings from this package's
dependencies and none from a Qavren assembly. Under the default link mode and
under `MtouchLink=SdkOnly` the Apple SDK keeps a NuGet assembly whole unless it
is marked trimmable, so the trimmer analyzes code nothing calls:
`BpeOptions(string, string)` in `Microsoft.ML.Tokenizers` (`IL2026`) and an
unused suppression in `Google.Protobuf`'s `JsonFormatter` (`IL2121`). Qavren
uses neither. If your build treats warnings as errors, add
`<WarningsNotAsErrors>$(WarningsNotAsErrors);IL2104</WarningsNotAsErrors>`.
Measured on a non-MAUI `net10.0-ios` consumer of `Qavren.Edge.Embeddings.Onnx`
and `Qavren.Edge.Chat.Onnx`, iOS 27.3 arm64 simulator, SDK 10.0.401. Not run on
a device, and `MtouchLink=Full` is unmeasured.

On some build hosts NuGet restore resolves ONNX Runtime's Linux glibc
libraries as the Android native asset, and the APK then fails its first ORT
call with `DllNotFoundException`. Seen on GitHub's Azure-hosted `ubuntu-24.04`
runners, not on the AWS-hosted ones. `Qavren.Edge.Onnx` carries a build target
that removes those files from an Android app's publish set and logs
`Kept a glibc native out of the APK` for each one. The `.aar` copy is what
ships. A consumer needs no setting. The target touches only the
`Microsoft.ML.OnnxRuntime*` packages.

**No size number of our own is stated here until §19 item 3 is measured** —
the actual `.apk`/`.aab` delta and iOS `__TEXT` delta that adding
`Qavren.Edge.Onnx` costs a real package. That measurement lands in the
project vault first and then here, once it exists. Until then this section
states the platform ceilings and the bundle/download rule, not an estimate.

## Search scores: two different directions

`SearchAsync` (pure vector search) returns a **`vec0` distance** — lower is
better. `HybridSearchAsync` (vector + full-text, combined by reciprocal rank
fusion) returns an **RRF score** — higher is better. `Microsoft.Extensions.VectorData`
has no attribute or convention for declaring which direction a given `Score`
runs, so this is the one thing a caller has to just know rather than
discover from the type system.

## Explain a hybrid score

Use the concrete `EdgeVectorStore` to obtain a typed collection or a dynamic
collection. Pass the same input, keywords and options to inspect the lane ranks
and contributions in one search. The example above indexes both title and body,
so choose the full-text field explicitly.

```csharp
var collection = services.GetRequiredService<EdgeVectorStore>().GetCollection<string, Note>("notes");
var tuning = new EdgeHybridSearchOptions<Note>
{
    AdditionalProperty = note => note.Title,
    VectorWeight = 2,
    KeywordWeight = 1,
    RrfK = 60,
    CandidateCount = 40,
};

await foreach (var hit in collection.HybridSearchWithExplanationAsync(
    "water damage", ["roof", "leak"], 10, tuning, cancellationToken))
{
    Console.WriteLine($"Vector rank {hit.Vector.Rank}, contribution {hit.Vector.Contribution:G8}");
    Console.WriteLine($"Keyword rank {hit.Keyword.Rank}, contribution {hit.Keyword.Contribution:G8}");
    Console.WriteLine($"Fused score {hit.Result.Score:G8}");
}
```

Lower `RawScore` is better within each lane for this query (vector distance or
FTS5 BM25). Fusion uses one-based positions. With the settings above, ranks
2 and 1 contribute `2 / 62` and `1 / 61`. Use `Result.Score` for ranking.
The tests compare the contribution sum with an absolute tolerance of `1e-12`
at these weights. Ties have no guaranteed order.

A null rank and raw score mean the row missed that lane's candidate set.
It may still contain a search term. Its contribution is zero. A zero-weight
lane retains its rank. `CandidateCount` reports the effective limit, capped
at 4096. With empty keywords, hybrid search uses `top + skip` neighbors and
vector ranks alone. Plain `SearchAsync` returns distances without fusion.

## Semantic Kernel caveat

Semantic Kernel's `AsTextEmbeddingGenerationService()` adapter, when wrapping
a plain `Microsoft.Extensions.AI` generator, populates only `EndpointKey` and
`ModelIdKey` from `EmbeddingGeneratorMetadata` — it never sets `DimensionsKey`.
That means `GetDimensions()` on the SK-wrapped service returns `null` for a
Qavren generator, regardless of what `DefaultModelDimensions` reports on the
underlying `IEmbeddingGenerator`. This is upstream SK behaviour, not a gap in
Qavren's generator — recorded here so it is not mistakenly filed as a
Qavren.Edge bug.

## No `CompactAsync` in v1

`vec0` reclaims storage only when an entire chunk empties (roughly 256 rows
at the default chunk size), so a collection with heavy churn (frequent
updates and deletes) grows over time even though most rows are live. There is
no `CompactAsync` API in this version. The remedy is to drop the collection
and rebuild it from source data when reclaiming that space matters.
