# Qavren.Edge.Ingestion.DataIngestion

The `Microsoft.Extensions.DataIngestion` (MEDI) shim for `Qavren.Edge.Ingestion`, in both
directions: `EdgeDocumentConverter.ToMedi` / `FromMedi` between the suite's `ExtractedDocument`
and MEDI's `IngestionDocument`, `EdgeChunkerMediAdapter` (a MEDI `IngestionChunker<string>` over
the suite's chunkers), `EdgeVectorStoreMediWriter` (a MEDI chunk writer into the suite's vector
store) and `MediReaderAdapter` (a MEDI reader as an `IDocumentExtractor`). Built against the
zero-dependency Abstractions package only. **Prerelease only** while MEDI is: on a stable suite
tag `X.Y.Z` this package still packs as `X.Y.Z-preview`, so ask for it with `--prerelease`
regardless of the suite's own version.

```
dotnet add package Qavren.Edge.Ingestion.DataIngestion --prerelease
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
checks it against the SQLite table columns before reading chunks. SQLite does
not record whether a field was registered as Access or Display, so the writer
cannot detect a kind mismatch: the host must ensure both declarations agree.
Each value is read from the chunk's own metadata under the field's name. A
display field falls back to the document's `qedge.meta.<name>` fact. A chunk
without a valid access value fails the write with 6056 before any embedding, and
the document's stored chunks are deleted in a transaction even if cancellation
is requested during revocation. An access value belongs to the
document: two chunks of one document with different values fail the same way.
Each chunk's selected values are captured when it is received. Earlier chunks
with different access values (including NULL) are deleted before the producer
continues or anything is embedded; matching chunks remain.

Why a shim rather than a dependency on MEDI's implementation package is ADR 0011.

Sub-project README: [ingestion/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge

For CSV, pass a `CsvExtractor` result through `EdgeDocumentConverter.ToMedi`
and use `new EdgeChunkerMediAdapter(new CsvRecordChunker(), budget, tokenizer)`.
The adapter preserves logical records and repeated header context. Source offsets
refer to the reconstructed text from `FromMedi`, excluding the repeated header.
