# Qavren.Edge.Ingestion

An L2 recipe on top of `Qavren.Edge.VectorData` (SP2) and `Qavren.Edge.Sqlite`
(SP1) that turns a folder, a picker result or a single stream into a
searchable, hybrid-search-ready collection: plain-text and Markdown
extraction in the core, opt-in CSV, PDF and DOCX extractors, extensible
chunkers, content-hash incremental re-index, a budget that suspends on a
committed boundary, and durable per-document state.

## Getting started

Two calls. `AddIngestion` claims **two consecutive migration versions** —
`migrationVersion` (`N`) for the collection and `N + 1` for the three state
tables it owns (see ADR 0012) — and `AddOnnxIngestion` is the ONNX satellite
call that wires a real tokenizer and throttle in:

```csharp
builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "notes.db")
    .AddOnnxEmbeddings()                  // SP2
    .AddVectorStore()                     // SP2
    .AddIngestion(migrationVersion: 10)   // SP3 — claims 10 AND 11
    .AddOnnxIngestion()                   // SP3 — tokenizer + throttle, ONNX consumers only
    .AddPdfExtractor()                    // optional
    .AddDocxExtractor());                 // optional
```

```csharp
// For a missing model, first follow the embedding approval flow.
var pipeline = services.GetRequiredService<IIngestionPipeline>();

var result = await pipeline.RunAsync(
    IngestionSource.Folder(@"C:\docs", "*.md", recursive: true),
    options: new IngestionRunOptions { Budget = IngestionBudget.Background });

Console.WriteLine($"{result.Outcome}: +{result.ChunksAdded} −{result.ChunksRemoved} " +
                  $"({result.DocumentsSkipped} skipped) {result.SuspendReason}");
```

Use the registered store for search. Select the text field for hybrid search because the collection also indexes headings.

```csharp
var chunks = store.GetDynamicCollection(
    "chunks", IngestionSchema.BuildDefinition(dimensions: 384, DistanceFunction.CosineDistance, fullTextIndexed: true));

var search = new HybridSearchOptions<Dictionary<string, object?>>
{
    AdditionalProperty = row => row[IngestionColumns.Text],
};
await foreach (var hit in chunks.HybridSearchAsync("water damage", ["roof", "leak"], top: 10, options: search))
{
    var chunk = IngestedChunk.FromRecord(hit.Record);
    Console.WriteLine($"{chunk.DocumentId} §{chunk.Breadcrumb} {hit.Score:F4}");
}
```

## Packages

| Package | Depends on | Purpose |
|---|---|---|
| `Qavren.Edge.Ingestion` | `Qavren.Edge.VectorData` (project); `Markdig`; `System.IO.Hashing`; `Microsoft.ML.Tokenizers` | The core. `AddIngestion()`, the document model, the plain-text, Markdown and CSV extractors, built-in and registered chunkers, the token budget, xxHash128 content hashing, the recipe, the incremental diff, the runner, the chunk writer, the state migration, the lifecycle observer, the diagnostics contributor and the exceptions. |
| `Qavren.Edge.Ingestion.Pdf` | `Qavren.Edge.Ingestion`; `PdfPig` | `PdfTextExtractor`. **PdfPig is licensed Apache-2.0**, unlike the rest of this suite (MIT) — see ADR 0009 — which is exactly why it lives in its own opt-in package rather than the core: a Markdown-only app carries neither the Apache-2.0 term nor PdfPig's ~5.7 MB of assets unless it calls `AddPdfExtractor()`. |
| `Qavren.Edge.Ingestion.OpenXml` | `Qavren.Edge.Ingestion`; `DocumentFormat.OpenXml` | `DocxTextExtractor`. MIT, so this split is size, not licence: the nupkg is 14.66 MB. |
| `Qavren.Edge.Ingestion.Onnx` | `Qavren.Edge.Ingestion`; `Qavren.Edge.Embeddings.Onnx` (project) | `EdgeChunkTokenizer : IChunkTokenizer` over SP2's `IEdgeTokenizer`, `ResourceMonitorThrottle : IIngestionThrottle` over SP2's `IEdgeResourceMonitor`, and `AddOnnxIngestion()`, which derives the chunk budget from the resolved `EmbeddingPreset`. |
| [`Qavren.Edge.Ingestion.Rag`](src/Qavren.Edge.Ingestion.Rag/README.md) | `Qavren.Edge.Ingestion` and `Qavren.Edge.Rag` | `AddIngestionRetriever` searches ingested chunks by source and document. |
| `Qavren.Edge.Ingestion.DataIngestion` | `Qavren.Edge.Ingestion`; `Microsoft.Extensions.DataIngestion.Abstractions` (prerelease) | The MEDI shim, both directions — see ADR 0011. Ships prerelease only, against the zero-dependency Abstractions package; never references the MEDI implementation package. On a stable suite tag `X.Y.Z` it still packs as `X.Y.Z-preview` — `dotnet add package Qavren.Edge.Ingestion.DataIngestion --prerelease` to pick it up. |

No satellite references another. Dependency direction is strictly downward:
`Ingestion.{Pdf,OpenXml,Onnx,DataIngestion}` → `Ingestion` → `VectorData` →
`Sqlite` → `Core`.

## Rebuilding after a model change

Each managed collection has one embedding identity. Its first run records
`active_embedding:<collection>` in the existing prefixed metadata table in
the same transaction as the run row. A suspended first window therefore
belongs to the original model even before its document checkpoint.
Deleting documents leaves the identity in place.

`AddOnnxIngestion` derives the revision from the ordered model files, tokenizer,
preprocessing and output settings. With an external generator, set
`o.Model = o.Model with { EmbeddingRevision = "catalog-encoder-v3" };`
in `AddIngestion`. Change this stable revision when weights, tokenizer,
normalization or other embedding behavior changes. Keep the same generator
instance registered for writes and search, or expose its query sibling using
`EdgeVectorData.QueryGeneratorServiceKey`.

A populated index from an earlier release has no verified identity. Managed
search and ingestion refuse it with `IngestionRecipeChanged` (6009), even when
the dimensions match. The same rule applies to a model change, and to the
change of [tokenization](https://github.com/qavren-oss/qavren-edge/blob/main/docs/site/upgrading.md#5-token-ids-now-match-the-reference-tokenizer)
after `1.0.x`, which needs a rebuild with the same model. Neither
`Force` nor disabling `StrictRecipe` overrides it.

Keep the old registration and build a second collection from the source
documents. For example, if the original uses 10 and 11 and the next two
versions are free, add the following to the same builder.

```csharp
edge.AddOnnxEmbeddings("v2", o => o.Preset = EmbeddingPresets.MiniLmL6V2Fp32)
    .AddVectorStore("v2")
    .AddIngestion(12, o =>
    {
        o.CollectionName = "chunks_v2";
        o.StoreName = "v2";
    })
    .AddOnnxIngestion("v2");
```

Approve the keyed provisioner's plan, then call
`await pipeline.RunAsync(source, "chunks_v2", cancellationToken: ct)` for
each source. Check the outcomes, failed counts and expected search hits before
selecting the keyed store and `chunks_v2` in your application. Use the original
store and model for a previously identified old collection. For a legacy
collection, keep the old application and database backup until the rebuild
is validated. No automatic cutover or deletion occurs.

Vector and hybrid search through the DI store check compatibility before
embedding. Raw SQL, manually constructed low-level stores and caller-supplied
vector values cannot prove vector provenance. Use only vectors generated
in the registered space.

## Staged index migration

Use this opt-in path for an existing file-backed ingestion collection when
search must stay available during a rebuild. Keep the original registration
and both model revisions. Use one **new** application-assigned migration
version above every version already used in the database. This example
assumes version 12 is free after the original pair 10 and 11. It is independent
of the separate-collection example above.

```csharp
// After AddIngestion(10) and AddOnnxIngestion() for the original "chunks".
edge.AddIndexMigrations(12, "chunks")
    .AddOnnxEmbeddings("next", o => o.Preset = EmbeddingPresets.MiniLmL6V2Fp32)
    .AddOnnxIndexProfile("next");
```

Use `Qavren.Edge.Ingestion.Onnx` and the same key for the target embedding
registration, profile and `IEmbeddingModelProvisioner`. Provision the target
only after approval. The profile checks local files without downloading.
For an external model register a keyed `IndexProfile` with an explicit
`EmbeddingRevision`, tokenizer, matching document generator and a local
availability check that verifies the assets. Supply a query sibling through
`EdgeVectorData.QueryGeneratorServiceKey` for asymmetric embeddings. Each
key must keep its original meaning across restarts.

```csharp
var index = services.GetRequiredService<IngestionIndex>();
var request = new IndexRebuild("next", sources,
    [new IndexProbe("first aid", "manuals", "safety.md")])
{
    ReserveBytes = 64L * 1024 * 1024,
};
var plan = await index.PlanAsync(request, "chunks", ct);
if (plan.Ready)
{
    var published = await index.RebuildAsync(request, "chunks", ct);
    // Save published.Id if the application may need to roll back.
}
```

- Provide **all** sources as a stable snapshot. Each must be repeatedly
  enumerable and each item reopenable. Exclude a previously indexed document
  only by listing its exact `(sourceId, documentId)` pair in `request.Removed`.
  Keep IDs and source order stable during retries. The coordinator hashes
  documents before building, checks the per-document recipe and scans again
  before publication. Pin mutable cloud sources to immutable revisions.
- Inspect `SourceIds`, `DocumentCount`, `TargetIdentity`, `ModelAvailable`,
  estimated vector, text, index and WAL bytes and `FreeBytes`. Allow extra
  space for compressed documents, overlap and concurrent WAL growth. Preflight
  is an estimate. The rebuild checks space again between sources and windows.
  A nonempty target needs a known query returning its expected document in
  the first ten results. Include probes representative of the collection.
- `ListAsync` reports durable state and completed sources. A suspended or
  failed build remains private. Retry `RebuildAsync` with the same profile
  and snapshot. A partial source reuses durable per-document state. Failed
  documents remain retryable. Changed inputs or schema require explicit
  `DiscardAsync(pending.Id, "chunks", ct)` and a fresh plan. Cancellation,
  sleep and stop do not auto-resume work. During staging ordinary runs,
  removal and pruning return the retryable busy code 6008.
- Validation checks document status and hashes, chunk keys, vector width
  and row correspondence, FTS5 integrity and known hits. A failed probe
  returns the build to `Building`. The active row changes in one transaction
  only if the expected predecessor still matches. Await the result before
  treating publication as successful. After a crash inspect `ListAsync`.
- `AddIngestionRetriever` resolves each request once. For direct searches
  hold `using var snapshot = await index.OpenAsync("chunks", ct);` through
  the entire enumeration of `snapshot.Collection.SearchAsync(...)` or
  `HybridSearchAsync(...)`. A missing matching profile or model prevents
  selection. Never write through this physical handle. Manual VectorData
  collections, raw SQL and the low-level DataIngestion writer bypass logical
  routing. Every writer must use the managed pipeline.
- `RollbackAsync(published.Id, "chunks", ct)` requires a retained, usable
  predecessor. The first ordinary write attempt clears rollback eligibility
  before mutation, even if it fails. Rebuild from current sources afterwards.
  Rollback restores the previous index only. Coordinate source versions with
  the application. Migration-owned tables stay in the database. Keep the
  previous generator and its model available. Provisioning a different ONNX
  revision under the same model ID can purge the previous revision from the
  shared store. Preserve a separate local copy before changing revisions.
  Use distinct model IDs if both revisions must remain loaded together.
- Use `DiscardAsync` only during exclusive maintenance. It refuses active
  and rollback targets and outstanding managed readers. Use a private local
  filesystem with reliable file sharing locks. All hosts must use the same
  database path, registration and migration version. Lock files beside the
  database coordinate writers and readers. Leave them in place. Stop external
  readers and writers before cleanup. The application owns model retention
  and must verify every reference before deleting a model.

The sample leaves staged migration disabled. Its Search and Ask pages both
use logical reads, so they follow the same generation when enabled.

## Same-model refreshes

Chunking and extractor changes normally re-index affected documents.
`StrictRecipe` checks a source before writing, buffering its selected item
handles in memory. A failed extraction leaves prior chunks searchable
as the last successful content. Its checkpoint stays failed and stale,
cannot donate vectors and retries even if size and timestamp match.
A failed file with no indexed chunks stays skipped while its bytes and
recipe remain unchanged. Committed windows of an interrupted document
can be visible before its checkpoint. Re-run the same source to finish it.
Until then its checkpoint reads `InProgress` in the state table. It counts as
stale and not as indexed, no gate skips it, even when the old bytes come
back, and it cannot donate vectors.

A source id owns its documents. A completed run and `PruneAsync` remove
everything stored under that id that the source no longer yields. That
includes the chunks of an interrupted document and chunks
`EdgeVectorStoreMediWriter` wrote under the same id. Write one source id
through one pipeline.

`PruneAsync` first checks that the collection carries this configuration's
embedding identity, as a run does, and is refused with
[6009](../foundation/docs/errors.md) otherwise. A `CollectionName` that differs
from the stored one only by case is refused with the same code by runs, sweeps
and removals: SQLite keeps both names in one table.

## Selected metadata

A collection can store up to 16 declared scalar fields on every chunk, for host
filters and citation display. Nothing is stored unless a field is declared.

```csharp
edge.AddIngestion(1, o =>
{
    o.MetadataFields.Add(new("tenant", IngestionMetadataKind.Access) { IsIndexed = true });
    o.MetadataFields.Add(new("title"));
    o.MetadataMigrationVersion = 3;
});

var item = new DocumentSourceItem("warranty.md", IngestionMediaTypes.Markdown, open)
{
    Metadata = new Dictionary<string, string> { ["tenant"] = "acme", ["title"] = "Warranty" },
};
```

- A field name is a lower-case identifier (`^[a-z][a-z0-9_]{0,62}$`) and the
  metadata key it is read from. It cannot reuse a schema column or repeat. Types
  are `string` (the default, `MaxLength` 256, at most 4096) and `long`.
- An `Access` field is read from `DocumentSourceItem.Metadata` only, never from
  extracted content. A document without a valid value, or whose metadata throws
  when it is read, fails with [6056](../foundation/docs/errors.md) and its chunks
  are removed.
- A `Display` field takes the item's value, otherwise `ExtractedDocument.Metadata`.
  A malformed or oversized value is stored as null. Nothing is truncated.
- `MetadataMigrationVersion` numbers the migration that adds the columns. It must
  be above both ingestion migrations and above every migration the database has
  already applied. It only adds what is missing: to add a field later, declare it
  and raise the version. Rows written before it read back with empty
  `IngestedChunk.Metadata` until the next run.
- A run is refused with [6011](../foundation/docs/errors.md) when a declared
  field has no column, when its column does not have the type's SQLite affinity
  (`TEXT` for `string`, `INTEGER` for `long`), or
  when another table owns an indexed field's index name
  (`<collection>_<field>_index`). A type cannot change in place: declare the
  field under a new name and drop the old column.
- The migration also records each field's kind in the table
  `qedge_ingest_metadata_kind`, in the transaction that adds the columns. The
  table's name does not follow `StateTablePrefix`. Every run, and
  [`EdgeVectorStoreMediWriter`](src/Qavren.Edge.Ingestion.DataIngestion/README.md),
  compares its declaration with that record before it reads a document. It is
  refused with [6011](../foundation/docs/errors.md) when the kinds differ, when a
  declared field has no record, and when a recorded `Access` field is left out
  while its column is there.
- A recorded kind does not change, whatever the version. Declare a field under a
  new name, raise `MetadataMigrationVersion` and move your filters to the new
  field. From `Display` to `Access`, the new column starts empty and only the host
  fills it, so no value a document supplied counts as an access value. From
  `Access` to `Display`, a document can supply the new field's value when the host
  does not, so no access filter may use it.
- Do not rename the old column to the new name or copy its values into the new
  column. Values that are in a column when its kind is first recorded count as the
  host's. A host may fill the column from its own data.
- To retire an `Access` field, drop its index and its column in a migration of
  your own. Check there that the column exists, because a new database never had
  it. The record stays, so the name keeps its kind.
- A database from a preview build that did not record kinds is refused with 6011.
  So is a run that declares no field, when an earlier run wrote the collection's
  rows under declared fields and their columns are still there. Declare every field
  the database had, each with the kind it had, and raise
  `MetadataMigrationVersion`, or drop the fields' indexes and columns. If the
  message then still names columns, and they are your own and never were fields, set
  `metadata_hash` to `NULL` in the collection's rows of `<prefix>_document`. A run
  does not notice a field you leave out while you declare others.
- That migration records the kinds as you declare them. It trusts that the stored
  values were written under those kinds and cannot check it. If an earlier build or
  a writer declared a field `Display` that is `Access` now, declare it under a new
  name instead.
- An `Access` field of type `string` whose column already exists must use
  SQLite's `BINARY` collation, the default. A run is refused with
  [6011](../foundation/docs/errors.md) over any other collation. Under `NOCASE` a
  filter for `acme` would also return `ACME`; under `RTRIM`, `acme` followed by
  spaces.
- Each run compares a fingerprint of the policy version, the declared fields and
  the item's values before the timestamp and hash skips. A changed document has
  its rows updated in place with no embedding call. The item's values are written
  before the file is opened, so a tightened access value holds even if extraction
  or embedding then fails. If an access value cannot be written, or the chunks of a
  document without one cannot be removed, the run ends `Failed` with
  [6205](../foundation/docs/errors.md). A document a run stopped inside is visited again
  on the next run, whatever the item's values are by then. A reused vector is
  stored under the receiving document's values. Raise `MetadataPolicyVersion` when the meaning of the values
  changes: every document refreshes on its next run. A document written
  while no field was declared refreshes once the fields are declared again.
- Read the values from `IngestedChunk.Metadata`. A dynamic collection opened by
  hand needs the four-argument `IngestionSchema.BuildDefinition`.

Limits: filtering is equality in the host filter (see
[Qavren.Edge.Ingestion.Rag](src/Qavren.Edge.Ingestion.Rag/README.md)), with no
per-request metadata scope. Declared fields cannot be combined with
`AddIndexMigrations`. An `Access` field cannot be combined with `StrictRecipe`
([6005](../foundation/docs/errors.md)): strict mode asks every extractor
before its first write, and an access value is written before any extractor is
asked. Rows change only when a run reaches their document, so
after changing an item's values or the policy version, run ingestion before
serving searches. A run and a writer check the declarations once, when they
start, so do not migrate a database while another process is ingesting into it.
Host-defined triggers on the collection's table or on the
ingestion state tables that suppress or rewrite the library's writes are not
supported.

With declared fields, a run copies an item's `Metadata` as the source yields it,
so changing or reusing the dictionary afterwards does not change the item's
metadata. The filter and the extractor see the values as they were when the item
arrived. `OpenAsync` is called later, and more than once: each item's delegate
must capture what it needs to choose its content, not read it from a dictionary
the source reuses. Changing the dictionary from another thread while it is being
copied is not safe: the source must not yield an item until its values are final.

The copy is read-only. A `Dictionary<string, string>` keeps its key comparison
for undeclared keys, so a comparer whose answers change can still change those,
never a declared field. Any other dictionary answers for the declared fields, and
for other keys exactly as it lists them. Listing the metadata gives the keys as
the host spelled them, so look a declared field up by its name. A key whose value
threw when it was read throws again and leaves the other keys readable. Listing
the metadata then throws too, because the list would not be complete. If the
dictionary stops listing its keys part way, or cannot list them, a key that was
not read throws.

`IngestionSource.Items(IEnumerable<DocumentSourceItem>, string)` copies each
item's `Metadata` when it is called, before the declared fields are known.
Metadata that is not a `Dictionary<string, string>` must list its keys, and must
itself answer a lookup for the declared, lower-case name: an ordinal
`ReadOnlyDictionary` that holds only `Tenant` has no value for `tenant`. It is
asked only for the keys it lists and their lower-case forms, and so is a
`Dictionary<string, string>` whose comparer is not one of .NET's own. A declared
field that is not answered for counts as missing, so an `Access` field fails the
document with 6056 and its chunks are removed. Yield a dictionary with any other
key comparison from the streaming overload, which asks it for each declared field.

## Selecting a chunker

`Auto` uses the highest-priority registration for the extractor's advertised
input type. An exact input match wins, then the extractor's first advertised
type, then `application/octet-stream`. An extractor changing its output type
cannot switch the route after the timestamp and content checks. Without a
matching registration, Markdown and DOCX use headings, CSV uses records,
and other inputs use plain chunking. Explicit IDs override Auto. An inapplicable
built-in structural ID falls back to plain with event 922.

```csharp
// In the existing builder callback, before or after AddIngestion.
edge.AddChunker(myChunker, ["text/notes"], priority: 10);
edge.AddCsvExtractor(hasHeader: true);
```

Implement `IChunker` as a deterministic, thread-safe synchronous operation
over the supplied document. Do no I/O. The caller owns the shared instance.
Omit media types for explicit selection with `IngestionOptions.ChunkerId`.
Keep IDs stable and ordinal. Use a positive version and bump it for every
output-affecting change. Reserved or duplicate IDs and tied priorities for
the same type fail configuration with 6005. Registrations freeze per provider.

Yield zero-based consecutive ordinals, nonempty bodies and embedding text,
and half-open UTF-16 offsets into `ExtractedDocument.Text`. Report the body
token count. Respect the body, breadcrumb, prefix and special-token budgets
and the configured overflow policy. The runner validates custom drafts before
the first write. Test determinism by repeating the same input and settings.
Custom extractors can provide `RecipeSettings` for output-affecting settings
outside their version. Use a stable, non-sensitive value.

The run hash describes the collection baseline. The stored document recipe
includes the selected extractor and route. Default plain and Markdown
recipes retain their hashes. Changing the selected chunker version, normalization,
CSV settings, DOCX output settings or route triggers a same-space refresh.
Unrelated registrations leave the document alone. `StrictRecipe` refuses
drift before writing. Display-only edits can repair stored provenance
without embedding again, even with position-only repairs disabled.

### DOCX headings

`AddDocxExtractor()` enables literal outline titles. Choose split levels 1–9
with `SplitHeadingLevels` (default 1–3). Preamble and short-section options
work as for Markdown. Heading-free documents retain plain chunking.
`PrependHeadingPath = false` keeps the breadcrumb for display and omits it
from embedding input. A forced refresh repairs old display metadata on
documents that would otherwise be skipped.

### CSV records

Without registration, `.csv` retains its plain-text handling. Register
`AddCsvExtractor(hasHeader: true)` or pass `false` for data without a header.
It handles `text/csv` and plain-text `.csv` items, with the same BOM,
UTF-8 probe and Latin-1 fallback as plain text. The delimiter is a comma.
Quotes must start at the field boundary. Double a quote to escape it.
Quoted line breaks stay in the record. Blank lines outside records are
ignored. Empty and header-only files produce no chunks.

Defaults allow 1,048,576 UTF-16 units per serialized field (including quotes)
and 100,000 nonblank records including the header. Configure `maxFieldChars`
and `maxRecords` alongside the document byte limit. Malformed quotes fail
with 6104 and size limits with 6052. Rows pack without overlap. A header or
record that cannot fit intact including required context fails the document
with 6152 for every overflow policy. No partial row is indexed.

With `RepeatTableHeaderRow` on, each passage includes the header in its
display and embedding text. Source offsets cover only the original data
rows. Editing the repeated header changes every affected embedding hash
and chunk key. Turning repetition off keeps the header once in the original
stream, so later unchanged chunks can retain their vectors. Changing the
header choice or repetition policy changes the recipe and reprocesses the
document. The DataIngestion adapter uses offsets into its rebuilt buffer.

## The chunk budget

`ChunkOptions.Resolve(model, tokenizer)` runs at startup when the tokenizer is local.
If the ONNX model is absent, the host still validates the generator, schema,
preset and extractors. Status reports `RecipePending` until `GetRecipeAsync` or
`RunAsync` prepares the recipe after [explicit provisioning](../embeddings/README.md#explicit-model-provisioning).
Ignore the empty hash and recipe-stale count while pending. The resolved budget
uses the following settings.

| Knob | Default | On MiniLM-int8 (256) | On bge-small (512) |
|---|---|---|---|
| `MaxTokens` | `MaxSequenceLength − SpecialTokenOverhead − HeadingPathTokenBudget − DocumentPrefixTokens` | **222** | **478** |
| `HeadingPathTokenBudget` | 32 | 32 | 32 |
| `OverlapTokens` | `max(8, (MaxTokens * 15 / 100) / 8 * 8)` — integer arithmetic throughout | **32** | **64** |
| `MinTokens` | `max(16, MaxTokens / 8)` — integer division | **27** | **59** |

`SpecialTokenOverhead` — the tokens `BertTokenizer.EncodeToIds` adds by
default that `CountTokens` never reports — is measured at **2** against the
shipped `Microsoft.ML.Tokenizers` assembly, for both pinned profiles
above. A chunk sized to exactly the ceiling by `CountTokens` alone would
encode to two more ids than the model accepts and be silently truncated,
which is why `SpecialTokenOverhead` is subtracted before `MaxTokens` is ever
handed to a chunker.

A **prefixed** profile — one whose `DocumentPrefix` is non-empty, such as
`nomic-embed-text-v1.5-int8`'s `"search_document: "` — resolves a different
triple, because `DocumentPrefixTokens` is `tokenizer.CountTokens(prefix)` and
is not zero for it. That triple is deliberately **not** tabulated here: it
depends on the tokenizer's vocabulary, and a number that depends on the
vocabulary is computed when the recipe is prepared.

## What re-running over an unchanged corpus costs

One sequential, 64 KiB-buffered read per document, to compute its content
hash. Unchanged indexed documents need no embeddings or chunk writes.
The run still records history and stamps the documents it saw.

The diagnostics contributor's `recipeStaleDocuments == 0 && staleDocuments ==
0 && lastRunOutcome == Completed` means **nothing known is outstanding**: no
recipe bump to absorb, no pruning sweep owed, and the last run finished
cleanly. It does **not** mean the files on disk are unchanged — discovering
that costs exactly the read-per-document pass above, which is what a run
with `IngestionBudget.Quick` is for. A consumer who reads the first sentence
as the second will stop re-indexing edited files, because nothing in the
diagnostics keys tells them a file changed without actually opening it.

## The `Sleeping` budget arithmetic

Three lifecycle observers run back to back, awaited in sequence, on the
platform callback thread when the app is about to background:

1. **`IngestionLifecycleObserver`** (SP3) sets the stop flag, awaits the
   runner's next committed checkpoint within `SleepGraceBudget` (750 ms,
   validated ≤ 2 s). SP3's collection is
   registered through SP2's `AddVectorCollectionMigration` (ADR 0012), so it
   is one of the collections the **next** observer merges — SP3 no longer
   runs a merge of its own.
2. **SP2's `VectorDataLifecycleObserver`** runs its bounded FTS5 merge —
   `INSERT INTO "<t>"("<t>", rank) VALUES ('merge', 500)` — 500 pages, at
   most 4 iterations, against a 2-second budget, once per **registered**
   full-text collection, SP3's included.
3. **SP1's SQLite observer** runs `wal_checkpoint(TRUNCATE)` against a
   database nobody is writing to any more, because the stop flag was set and
   awaited first.

For the common shape — one SP3 collection, nothing else registered — the
chain is `SleepGraceBudget` plus one merge, well inside iOS's documented ~5 s
`applicationDidEnterBackground:` window. An app that also registers its own
collections through `AddVectorCollectionMigration` pays SP2's merge again for
each one, and enough of them can push the chain past that window — fewer
registered full-text collections, or a lower `SleepGraceBudget`, is the
remedy.

## Sources on iOS and Android

`IngestionSource.Folder` is a filesystem-path factory: correct for desktop
and for app-private storage, wrong for a location the user picked. A folder
chosen through Android's Storage Access Framework is a `content://` tree
URI, not a path; a file or folder chosen through an iOS/Mac Catalyst document
picker is a security-scoped URL. Neither can be walked with
`Directory.EnumerateFiles`. `IngestionSource.Items` is the shape that
expresses a picker result instead:

```csharp
// MAUI, both platforms. The handle stays opaque to SP3.
var picked = await FilePicker.Default.PickMultipleAsync(options);

var source = IngestionSource.Items(
    picked.Select(f => new DocumentSourceItem(
        DocumentId: f.FileName,                       // stable id the app chooses
        MediaType:  f.ContentType ?? IngestionMediaTypes.FromExtension(f.FileName),
        OpenAsync:  async ct => await f.OpenReadAsync(),   // re-openable; see below
        Path:       f.FullPath,                            // diagnostics only
        SizeBytes:  null)),                                // unknown: see below
    sourceId: "user-picked");

await pipeline.RunAsync(source);
```

Three traps, each the mistake a consumer makes first:

1. **`DocumentId` is the app's choice and must be stable across runs.** Every
   state row is keyed on `(collection, source_id, document_id)`; an id
   derived from a SAF URI the OS re-issues between sessions turns every
   re-run into a full re-index. Use a filename, a relative path, or the
   app's own record id — never a raw `content://` string unless the
   permission is persisted.
2. **`SizeBytes` is legitimately unknown here.** A picker result frequently
   cannot report a size up front, which is exactly why the document-size
   ceiling has a counted-read path, not only an enumeration-time gate.
3. **`OpenAsync` is called twice**, and on iOS it must re-acquire the
   security scope — `StartAccessingSecurityScopedResource()` /
   `StopAccessingSecurityScopedResource()` — on **each** call. A delegate
   that starts the scope once outside `OpenAsync` and never stops it leaks
   it.

## `PageBudget`'s honest limitation

`PdfExtractorOptions.PageBudget` (20 s default) is a between-pages watchdog,
not a timeout, and that distinction is deliberate rather than an oversight:
PdfPig's per-page surface — `doc.GetPages()`, `page.Letters`,
`ContentOrderTextExtractor.GetText(page)` — is fully synchronous and takes no
`CancellationToken`. `PageBudget` bounds the realistic case, a document with
many individually reasonable but cumulatively slow pages; it does **not**
defend against a single page that never returns, because nothing in-process
can abandon a synchronous call mid-parse without leaving the `PdfDocument`
and its stream in an undefined state. The only real defence against a
wedged page is the consumer's own process-level budget.

## Samples

`ingestion/samples/` holds two single-TFM class libraries —
`Ingestion.Background.iOS` (a `BGProcessingTask` / `BGContinuedProcessingTask`
wiring) and `Ingestion.Background.Android` (a foreground-promoted `Worker`
wiring). The solution compiles both so they never silently rot on an API
rename, but nobody installs them: they exist so each platform's background
wiring lives somewhere a reader can copy from, not as shipped packages.

## Trim warnings

Spec 17 item 4, measured rather than assumed. `embeddings/tools/Qavren.Edge.TrimSmoke`
is published with `-p:PublishTrimmed=true` twice from one project — once with
the core alone, once with `-p:QedgeTrimSatellites=true`, which adds the Pdf and
OpenXml `ProjectReference`s, the four embedded fixtures and the
`QEDGE_TRIM_SATELLITES` compile symbol the console's `#if` switches on — and
each publish log is scanned for `IL2xxx` / `IL3xxx` lines. Nothing in either
publish graph suppresses a trim warning: no `SuppressTrimAnalysisWarnings`, no
`TrimmerSingleWarn` override, no `NoWarn` on an `IL` code in any `src/` project
or in the console (two *test* projects mute `IL2026`; neither is referenced
here). The repo-wide `TreatWarningsAsErrors` reaches ILLink too, so a trim
warning would have failed the publish outright rather than scrolled past.
Both runs below exit 0 through `EdgeDynamicVectorStoreCollection`, on SDK
10.0.401, `win-x64`, 2026-09-11. The `linux-x64` leg is the `trim-smoke` CI
job's.

### Core only

`Qavren.Edge.Ingestion` plus its Markdig, System.IO.Hashing and
Microsoft.ML.Tokenizers references, running the Markdown one-document path
(a heading, a fence and a table, chunked by `markdown-heading` and read back
through the dynamic collection): **this publish was warning-free.**

Markdig — the one core dependency that declares neither `IsTrimmable` nor
`IsAotCompatible` — survived the trimmer with nothing to say; the two
reflection sites it does carry (`Markdown.Version`'s `GetCustomAttribute` and
the `Configure(string)` switch) are not on SP3's path, and the linker agreed.
The Markdown extractor therefore stays in the core; the open risk that it
might need a satellite of its own is closed on this evidence.

### With the Pdf and OpenXml satellites

The core above plus `Qavren.Edge.Ingestion.Pdf` (PdfPig 0.1.16, six
assemblies) and `Qavren.Edge.Ingestion.OpenXml` (DocumentFormat.OpenXml, two
assemblies), ingesting the committed `minimal-text.pdf` byte for byte and a
DOCX the console assembles from the three embedded `run-split` parts: **this
publish was warning-free.**

Neither `DocumentLayoutAnalysis.Export` nor `OpenXmlValidator` is on SP3's
path, which is the assumption spec 17 item 4 made, and the linker produced no
`IL2104` for any of the eight third-party assemblies. The CI step for this
variant is `continue-on-error` for one release cycle; on this measurement it
could be promoted to required.
