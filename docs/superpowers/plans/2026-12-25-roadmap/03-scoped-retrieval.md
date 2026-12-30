# 03 · Request-scoped retrieval and selected metadata

**P1 · Following release.** Let an application narrow a single turn to selected sources and documents. Preserve the host's mandatory filter and return usable provenance in citations. Ship existing-field filtering before any schema change.

## 1. Define scope at the request boundary

- [x] In `chat/src/Qavren.Edge.Rag/RagSource.cs` extend `RetrievalRequest` with an optional immutable scope. Start with source IDs and source-qualified document IDs. [The current schema](../../../../ingestion/src/Qavren.Edge.Ingestion/IngestionSchema.cs) indexes both. A document ID alone is ambiguous across folders.
- [x] Add a typed helper over `ChatOptions.AdditionalProperties`. Snapshot the caller's collections at the start of each turn, normalize duplicates and bound list lengths. Distinguish an absent scope from an empty allowed set. Empty means zero results. Reject malformed input and required-but-missing scope before retrieval. Strip private scope values before passing cloned options to an external chat client.
- [x] In `RagChatClient` pass the per-turn snapshot to the retriever. Provide an explicit capability for scoped retrievers so an old delegate cannot silently ignore a supplied restriction. Enforce required scope even when `ShouldRetrieve` would skip retrieval. Preserve existing behavior for unscoped callers.
- [x] Keep application authorization outside model output and document metadata. For a mandatory policy, bypass `ContinueOnRetrievalFailure` on scope errors, unsupported translation and unavailable scope enforcement. Do not retry with broader criteria. Document that callers must segregate chat history when switching users or access domains.

## 2. Reuse the database filter pipeline

- [x] In `VectorStoreRetriever.cs` add a configured mapping from a validated scope to a typed predicate. Combine it with `Options.Filter` by replacing the lambda parameter and joining with `AndAlso`. Avoid compiled delegates or invocation expressions that the translator cannot inspect. Keep registration options unchanged across requests.
- [x] Feed the combined predicate to both search options. Test vector, hybrid, no-keyword fallback, skip, threshold and restricted results fewer than top K. Use [the existing filter translator](../../../../embeddings/src/Qavren.Edge.VectorData/Internal/EdgeFilterTranslator.cs) and parameter binding. Reject unsupported fields. Exercise a dynamic dictionary indexer using real SQLite.
- [x] Seed the nearest vectors and strongest keyword matches outside scope, with lower-ranked valid records inside. Assert the full requested number of authorized results when available. Inspect the generated SQL for both candidates before their limits. This tests ranking as well as isolation.

## 3. Provide an ingestion retriever

- [x] Add a built-in `AddIngestionRetriever` extension in a small optional `Qavren.Edge.Ingestion.Rag` project under `ingestion/src` referencing ingestion and RAG. Keep both existing packages independent so `Qavren.Edge.Rag` remains usable without ONNX, SQLite or ingestion. Include it in the solution, package metadata, pack assertions, DocFX and dependency inventory from [12](12-docs-release.md). Add real SQLite integration coverage in a dedicated test project.
- [x] Replace the [quick-start delegate](../../../../docs/site/getting-started.md) with a registration taking the logical ingestion collection name and optional scope policy. In the MAUI sample keep notes searchable and demonstrate the new adapter on ingested chunks. Verify the same registration serves both model and extractive clients.
- [x] Resolve the active collection through [02](02-index-migrations.md) at call time, including the query generator and actual schema. Use `IngestedChunk.FromRecord`. Project the stable chunk key, text, breadcrumb, page and source-qualified ID. Allow an application to supply a display title and safe URI. The source item's diagnostic path must stay private. Avoid attaching the raw record to published sources by default.
- [x] Exercise model-backed and extractive answers through the same retriever. Check vector distance versus hybrid relevance, ordinals after context trimming, URLs, quoted text and citation spans.

## 4. Add optional metadata in a follow-up

- [x] Define an opt-in schema of named, bounded scalar fields, their types and indexes. Start with equality on a small declared set. Keep host-controlled access fields separate from extractor output. Reject collisions, reserved columns, conflicting types and oversized values. Define a deterministic precedence for display metadata from `DocumentSourceItem` and `ExtractedDocument`.
- [x] Update `IngestionSchema`, `IngestionColumns`, `IngestedChunk`, `ChunkWriter`, `ChunkDiff` and the DataIngestion writer and converter together. Keep existing constructors and old records readable. Version the selection policy and use an explicit migration for new columns. Test a previous-release database without metadata.
- [x] Check a canonical selected-metadata fingerprint before timestamp and content skips. Refresh changed display or filter fields on unchanged chunks without generating new vectors. Re-extract when extractor or policy versions change. For vector reuse, always write the receiving document's metadata. An access restriction must take effect even if re-embedding fails. If required policy data is missing or stale, exclude the affected document. Declared limits: a row is refreshed when a run reaches its document, so run ingestion after a policy or value change before serving. Fields cannot yet be combined with managed index generations.

## Acceptance

- [x] Reject unpaired surrogates before a scope can match a different source or document through UTF-8 replacement. Cover ingestion, removal, the DataIngestion writer and real SQLite retrieval. Keep literal U+FFFD and valid surrogate pairs usable.
- [x] Interleave requests A and B on one service provider using a barrier inside retrieval. Give them the same document ID in different sources. Assert isolation across SQL hits, context sent to the model, sources, annotations, logs and subsequent requests. Cancel one while the other completes.
- [x] Change only a document's selected metadata, then rerun with identical bytes and timestamp. Verify the new filter and citation, zero unnecessary embedding calls and unchanged neighboring documents.

## Verification

```powershell
dotnet run --project chat/tests/Qavren.Edge.Rag.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project embeddings/tests/Qavren.Edge.VectorData.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.DataIngestion.Tests -c Release -p:TargetFrameworks=net10.0
```

Extend `VectorStoreRetrieverTests`, `PreFilterTests`, `VectorReuseTests` and `LoggingPrivacyTests`. Run the integration adapter's real SQLite test with the package or sample that owns it. Confirm no dependency on the integration package appears in the standalone RAG graph.

[Roadmap and shared checks](README.md)
