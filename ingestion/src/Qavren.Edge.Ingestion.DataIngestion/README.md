# Qavren.Edge.Ingestion.DataIngestion

The `Microsoft.Extensions.DataIngestion` (MEDI) shim for `Qavren.Edge.Ingestion`, in both
directions: `EdgeDocumentConverter.ToMedi` / `FromMedi` between the suite's `ExtractedDocument`
and MEDI's `IngestionDocument`, `EdgeChunkerMediAdapter` (a MEDI `IngestionChunker<string>` over
the suite's chunkers), `EdgeVectorStoreMediWriter` (a MEDI chunk writer into the suite's vector
store) and `MediReaderAdapter` (a MEDI reader as an `IDocumentExtractor`). Built against the
zero-dependency Abstractions package only. **Prerelease only** while MEDI is: on a stable suite
tag `X.Y.Z` this package still packs as `X.Y.Z-preview`, so name that version. `--prerelease`
can pick the older `X.Y.Z-rc.1` instead, because NuGet sorts `rc` after `preview`.

```
dotnet add package Qavren.Edge.Ingestion.DataIngestion --version X.Y.Z-preview
```

```csharp
IngestionDocument medi = EdgeDocumentConverter.ToMedi(extracted);
ExtractedDocument back  = EdgeDocumentConverter.FromMedi(medi);
```

Use well-formed Unicode for the writer's source ID and each document identifier.
The writer rejects unpaired surrogates before looking up the affected document.

When writing to a DI-managed ingestion collection, pass its registered document
generator to `EdgeVectorStoreMediWriter`. The writer checks the embedding space
before it generates vectors. External generators require a stable
`ChunkModelProfile.EmbeddingRevision`.

For a collection with declared metadata fields, open it with the four-argument
`IngestionSchema.BuildDefinition` and set the writer's `MetadataFields` to the same
list, including each field's kind. The writer freezes and validates the list and
checks it against the collection model and SQLite table columns before reading
chunks. A string Access field's column must use the `BINARY` collation.
To replace a non-`BINARY` Access column, declare the field under a new name and
drop the old column. A retired column that is still in the table has to stay in
both the writer's and the collection's list: the writer refuses undeclared
columns.

The writer also checks each field's kind against the one `AddIngestion` recorded
in the database, and refuses with 6011 when they differ. It finds the record
through the collection, so there is nothing to pass. A collection with no record
is refused as well: one that no `AddIngestion` declares the fields for, or one a
preview build created. Register it, or raise `MetadataMigrationVersion`, as
[Selected metadata](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md#selected-metadata)
describes. A collection that already holds rows from before its first
registration is then refused with 6009, because its embedding model is unknown,
and has to be rebuilt. Share the same list:

```csharp
IngestionMetadataField[] fields =
[
    new("tenant", IngestionMetadataKind.Access),
    new("title"),
];

edge.AddIngestion(1, o =>
{
    foreach (var field in fields)
        o.MetadataFields.Add(field);
    o.MetadataMigrationVersion = 3;
});

var definition = IngestionSchema.BuildDefinition(
    384, DistanceFunction.CosineDistance, fullTextIndexed: true, fields);
var collection = store.GetDynamicCollection("chunks", definition);
var writer = new EdgeVectorStoreMediWriter(collection, generator, "source")
{
    MetadataFields = fields,
};
```

Each value is read from the chunk's own metadata under the field's name. What is
there counts as the host's, so no chunker or enricher that derives values from
the document may write an access field's key. A
display field falls back to the document's `qedge.meta.<name>` fact. A chunk
without a valid access value fails the write with 6056, and the document's
stored chunks, including any earlier batches already embedded and written in
this call, are deleted in a transaction even if cancellation is requested
during revocation. An access value belongs to the
document: two chunks of one document with different values fail the same way.
Each chunk's selected values are captured when it is received. Earlier chunks
with different access values (including NULL) are deleted before the producer
continues or anything is embedded; matching chunks remain.
If the write fails after an access value changes, the document can have fewer
or no chunks until it is retried: the old chunks are removed first on purpose.
If enforcing access fails, the writer raises 6205: stored chunks may still
carry the old value, so do not serve searches relying on the new value until
enforcement succeeds.

Run only one `WriteAsync` at a time per document, and use one source id through
one pipeline: either the native runner or this writer, not both. Concurrent
writers can both succeed and leave a document's rows under different access
values. A document yielding no chunks is invisible to the writer, so its
stored rows are not revoked; the host must remove them itself.
An error on one document stops the write; later documents in the same call
are not processed and retain their prior rows, including old access values,
until the host retries. Earlier documents in the call may also be incomplete;
retry the whole call.
Host triggers that suppress or rewrite the library's writes on the collection
table are not supported.

Why a shim rather than a dependency on MEDI's implementation package is ADR 0011.

Sub-project README: [ingestion/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge

For CSV, pass a `CsvExtractor` result through `EdgeDocumentConverter.ToMedi`
and use `new EdgeChunkerMediAdapter(new CsvRecordChunker(), budget, tokenizer)`.
The adapter preserves logical records and repeated header context. Source offsets
refer to the reconstructed text from `FromMedi`, excluding the repeated header.
