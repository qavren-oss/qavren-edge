# 09 · Model-approved embedding widths

**P2 · Conditional.** Determine whether one smaller output width is worthwhile for `NomicEmbedTextV15Int8`. Keep 768 as its default. Require [02](02-index-migrations.md) for changing an existing index and [05](05-retrieval-evaluation.md) for a quality comparison.

## 1. Establish model and storage contracts

- [ ] Revisit [the SP2 design exclusion](../../../../embeddings/docs/superpowers/specs/2026-09-11-sp2-embeddings-vectorstore-design.md). MEVD callers may omit per-call generation options. Record an ADR choosing one immutable output width per registered generator and collection. Retain the fixed-width behavior for other presets.
- [ ] Check the reference inference instructions at the exact model revision pinned by `EmbeddingPresetManifests`. Identify approved widths, normalization order, epsilon and pooling conventions. Pick one candidate with explicit evidence for that revision. Stop if the reference cannot be reproduced. Do not infer support from a divisible graph width.
- [ ] Produce independent reference vectors for fixed documents and queries, including both Nomic prefixes. Record the revision, graph digest, model precision, reference code version, tolerance and input texts. Follow [existing fixture review practice](../../../../embeddings/tests/Qavren.Edge.Embeddings.Tests/Tier3/README.md). Keep the existing MiniLM fixtures intact.
- [ ] Before coding, record the maximum acceptable quality regression and minimum measured storage saving on the evaluation set. Compare against the same full-width model. A smaller vector cannot by itself establish a smaller download or lower inference memory.

## 2. Resolve width once

- [ ] In `embeddings/src/Qavren.Edge.Embeddings.Onnx` keep `EmbeddingPreset.Dimensions` as the expected graph width. Define an allowlist for supported outputs and an optional registration setting in `OnnxEmbeddingOptions`. Validate it in `OnnxEmbeddingsEdgeBuilderExtensions` before any provisioning. Test zero, negative, oversized and unapproved widths and two named registrations of one model.
- [ ] In `OnnxEmbeddingGenerator` distinguish graph width from resolved output width. Continue validating the actual ONNX tensor against the graph. Use the resolved output for generated arrays, `Dimensions`, `EmbeddingGeneratorMetadata`, diagnostics and dimension option checks. Matching per-call values succeed. Conflicting values fail before inference.
- [ ] In `EmbeddingPooler` test the reference sequence. For the candidate, verify full-width mean pooling and layer normalization, prefix selection to the approved dimension, then L2 normalization of that prefix. Confirm this order against the independent vectors. Preserve full-width behavior, zero-vector handling, padding masks and finite outputs. Avoid reducing the tensor stride to the output width.
- [ ] Apply the same resolved setting to the query and document generators. Share raw model assets and compatible sessions, while keeping registration-specific output metadata separate. Ensure caches keyed only by model ID cannot select the wrong width.

## 3. Integrate ingestion and search

- [ ] Update `OnnxIngestionBuilderExtensions.Project`, `ChunkModelProfile`, startup shape validation, the recipe identity and dynamic collection definition. Check explicit collection dimensions against generator metadata before any write. Review vector search input validation and sample assumptions about 384 or 768 dimensions.
- [ ] Add tests for typed and dynamic collections, string and vector queries, query prefixes, hybrid fallback, vector reuse and stale recipes. A mismatched existing index must require a staged rebuild. Confirm switching back selects the previous generator and collection together.
- [ ] Extend tier-three tests with a separately staged Nomic directory and file-only source. Add size and latency comparisons to `EmbeddingBenchmarks.cs` and `VectorSearchBenchmarks.cs`. Record actual database size at equal row counts including indexes and FTS. Report raw float payload separately as `4 × width × rows` bytes.

## Decision

- [ ] Compare held-out recall, MRR, nDCG, size, peak memory and latency with full width. Publish measured trade-offs and migration instructions only if parity checks and agreed thresholds pass. Otherwise retain the baseline and document why the candidate was declined. Binary quantization and arbitrary slicing remain out of scope.

## Verification

```powershell
dotnet run --project embeddings/tests/Qavren.Edge.Embeddings.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project embeddings/tests/Qavren.Edge.VectorData.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Onnx.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

Check `PoolerTests`, `GeneratorTests`, `PresetCatalogueTests`, `ProfileDriftTests` and `ProjectionGuardTests`. Run the new real-model cases with the staged Nomic assets and confirm they executed. The ordinary MiniLM lane cannot validate a Nomic width.

[Roadmap and shared checks](README.md)
