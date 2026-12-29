# 07 · Extensible chunking, DOCX headings and CSV records

**P1 · Later release.** Preserve structural context through extraction, chunking, indexing and citation display. Deliver the registry, DOCX support and CSV handling as separate changes. Use the existing [IChunker](../../../../ingestion/src/Qavren.Edge.Ingestion/IChunker.cs) ID, version and synchronous contract.

## 1. Open the factory without breaking existing recipes

- [x] In `ingestion/src/Qavren.Edge.Ingestion` inventory every call to `ChunkerFactory.Resolve` including startup validation, the runner, the DataIngestion adapter, tests and benchmarks. Add registration on the existing ingestion builder using `DocumentExtractorRegistry` as a reference. Freeze registrations per service provider. Require stable IDs, positive versions and deterministic media-type selection.
- [x] Preserve explicit built-in IDs, default Auto routing, the existing fallback event and unknown-ID refusal. Reject collisions with reserved IDs, duplicate IDs and ambiguous equal-priority media registrations at configuration time. Test two hosts with different registrations in one process. Document thread safety and that implementations cannot perform asynchronous I/O.
- [x] In `IngestionValidateStartupTask` replace the hard-coded chunker version switch. Determine the selected chunker and version before the timestamp and hash gates, using a stable media-type decision shared with execution. If an extractor can change media type, include its routing policy in the fingerprint or delay skipping until selection is known. Include output-affecting settings. Never derive a recipe from a runtime type name.
- [x] Preserve established hashes when behavior is unchanged, or document and test the one-time reindex when changing the hash format. Update `RecipeComposition.CurrentHashes` and diagnostics for supported extractor and chunker combinations. Test an unrelated registration change, selected-version change with identical bytes and auto-routing change. Verify both normal and strict recipe policies from [02](02-index-migrations.md).
- [x] Validate custom drafts before writes. Check half-open offsets into normalized text, ordinals, nonempty content, token limits, overflow handling and deterministic output. [ChunkDiff](../../../../ingestion/src/Qavren.Edge.Ingestion/Internal/ChunkDiff.cs) hashes `EmbedText`. Ensure changes in display-only provenance can be repaired without leaving stale breadcrumbs.

## 2. Route DOCX heading blocks

- [x] Extend `DocxExtractorTests` and `DocxFidelityTests` with inherited styles, localized names, explicit outline levels, tracked changes, skipped levels and body text that starts with a literal hash. Keep the existing `DocxEventWalker` heading classification.
- [x] Share the heading stack and section splitting from `MarkdownHeadingChunker`. Apply ATX and Setext cleanup only to Markdown. Read DOCX titles directly from the block ranges. Handle the DOCX outline range without assuming six Markdown levels. Preserve preamble, short-section merging, tables and heading-free documents.
- [x] Use `ChunkAssembly` for the breadcrumb budget, prefix reservation, offsets and final token count. Make the new DOCX routing explicit in the recipe. Test `PrependHeadingPath` on and off. Store the heading path either way and include it in embeddings only when requested.
- [x] Add an integration fixture that indexes a real DOCX, reads `IngestedChunk` and checks breadcrumbs and citation offsets through [03](03-scoped-retrieval.md). Compare existing Markdown golden files byte-for-byte.

## 3. Add CSV as an opt-in format

- [x] Preserve the existing `.csv` plain-text behavior until a CSV extractor is registered. Update `IngestionMediaTypes` and extractor selection so an explicit CSV handler wins for `text/csv` and the extension. Specify encoding, delimiter and header presence. Start with comma-separated records and an explicit header choice.
- [x] Reuse the existing bounded stream and decoding rules. Parse logical records with a quote-aware reader, including escaped quotes, commas, multiline fields, CRLF, BOM, trailing empty fields and a final record without newline. Emit `TableRow` blocks with offsets into normalized extracted text. Define typed errors for malformed quoting and configured size limits. Avoid logging cell contents.
- [x] Pack whole records up to the token budget. When `RepeatTableHeaderRow` applies, reserve header tokens before packing. Keep repeated headers as context for embedding and citation display while preserving source offsets for the original row. Define the overflow result for a header or individual row exceeding budget. Never split a quoted record at an embedded newline.
- [x] Add golden and property tests for empty input, header-only input, quoted multiline data, malformed rows, oversized cells, consistent offsets and identical repeat runs. Exercise the DataIngestion adapter. Document how header changes affect chunk keys, reuse and reindexing.

## Acceptance

- [x] A third-party chunker works through normal registration. Bumping its version reprocesses affected documents. No duplicate vectors remain. DOCX headings and CSV headers are visible with the correct passages. Compare [05](05-retrieval-evaluation.md) retrieval quality and token costs on the same fixtures.

Host results, compatibility decisions, model costs and remaining device checks are recorded in [STATUS.md](STATUS.md).

## Verification

```powershell
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Extractors.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.DataIngestion.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Onnx.Tests -c Release -p:TargetFrameworks=net10.0
```

Run the golden, chunker property, recipe drift, projection and extractor suites. Review each changed golden output against the intended routing change. Confirm existing registrations still work without the new options.

[Roadmap and shared checks](README.md)
