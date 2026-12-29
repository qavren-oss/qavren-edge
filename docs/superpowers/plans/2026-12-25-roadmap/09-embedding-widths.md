# 09 · Model-approved embedding widths

**P2 · Conditional.** Determine whether one smaller output width is worthwhile for `NomicEmbedTextV15Int8`. Keep 768 as its default. Require [02](02-index-migrations.md) for changing an existing index and [05](05-retrieval-evaluation.md) for a quality comparison.

## 1. Establish model and storage contracts

- [x] Revisit [the SP2 design exclusion](../../../../embeddings/docs/superpowers/specs/2026-09-11-sp2-embeddings-vectorstore-design.md). MEVD callers may omit per-call generation options. Record an ADR choosing one immutable output width per registered generator and collection. Retain the fixed-width behavior for other presets.
- [x] Check the reference inference instructions at the exact model revision pinned by `EmbeddingPresetManifests`. Identify approved widths, normalization order, epsilon and pooling conventions. Pick one candidate with explicit evidence for that revision. Stop if the reference cannot be reproduced. Do not infer support from a divisible graph width.
- [x] Produce independent reference vectors for fixed documents and queries, including both Nomic prefixes. Record the revision, graph digest, model precision, reference code version, tolerance and input texts. Follow [existing fixture review practice](../../../../embeddings/tests/Qavren.Edge.Embeddings.Tests/Tier3/README.md). Keep the existing MiniLM fixtures intact.
- [x] Before coding, record the maximum acceptable quality regression and minimum measured storage saving on the evaluation set. Compare against the same full-width model. A smaller vector cannot by itself establish a smaller download or lower inference memory.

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

- [x] Compare held-out recall, MRR, nDCG, size, peak memory and latency with full width. Publish measured trade-offs and migration instructions only if parity checks and agreed thresholds pass. Otherwise retain the baseline and document why the candidate was declined. Binary quantization and arbitrary slicing remain out of scope.

### 2026-12-27 decision — retain 768

[ADR 14](../../../../embeddings/docs/adr/0014-fixed-output-width.md) records the
width contract. **Do not implement sections 2 or 3.** The existing preset
failed all four reference cases on the same host. Absolute cosine distances
were 0.048323, 0.071137, 0.043121 and 0.059839 against a 0.0001 limit.
The pinned tokenizer splits `_` into token 1035. The shipping tokenizer
produces `##_` (29638) and splits the rest of each task name. Treat any fix
as a separate identity change with an explicit migration. A silent change
would break searches against already stored embeddings.

The test-only comparison isolates underscores in the two task prefixes.
It makes no general claim of parity on arbitrary text. All eight controlled
outputs matched the independent [reference](../../../../embeddings/tests/Qavren.Edge.Embeddings.Tests/Tier3/README.md#independent-nomic-width-study)
within 2e-15 cosine distance. The earlier Python ORT 1.27 reference differed
even with matching token IDs. Both sides used 1.30.0 for the decision.

#### Controlled host measurements

Windows x64, Ryzen 7 5825U AVX2, .NET 10.0.12, SDK 10.0.401,
`f9b1535` plus working tree. Plan 05 fixture `2026-12-26.1`, heading chunker,
35 chunks, 1,602 embedded tokens, FTS enabled, 23 queries of which nine
are answerable held-out queries. Five independent Release processes per
configuration, alternating width order. Medians below. First query follows
ingestion and includes the initial search setup. Peak working set covers
the entire process. Times are milliseconds.

| Mode | Width | Recall@5 | MRR | nDCG@5 | First | Warm p50 | Warm p95 | Peak bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Vector | 768 | 1 | 1 | 1 | 58.53 | 37.67 | 42.04 | 366219264 |
| Vector | 512 | 1 | 1 | 0.9960 | 58.71 | 37.29 | 41.54 | 365817856 |
| Hybrid | 768 | 1 | 0.9167 | 0.9367 | 67.68 | 37.81 | 41.43 | 367026176 |
| Hybrid | 512 | 1 | 0.9167 | 0.9367 | 69.23 | 38.61 | 42.10 | 366899200 |

The database plus WAL after checkpoint fell from 921,600 to 659,456 bytes
(28.4%). Raw float payload fell from 107,520 to 71,680 bytes. SQLite vector
chunks allocate capacity in blocks, so this small corpus cannot predict
savings at full occupancy. All ranks and recorded scores repeated with zero
scope violations. Only `ho-near-dup-staging-wal` lost held-out vector nDCG
(1 to 0.9639). The no-answer policy produced one false answer in vector
mode and none in hybrid mode at either width.

The controlled comparison passed the [preselected thresholds](STATUS.md#plan-09--nomic-output-width).
The production reference check failed independently. No mobile measurements,
download savings or inference memory reductions are established.

#### Reproduction

Stage the model and generate the independent file as described in the
reference guide. Run the controlled tests first. The separate explicit
shipping check below is **expected to fail** on this revision.

```powershell
$exe = 'ingestion/tests/Qavren.Edge.Ingestion.Tests/bin/Release/net10.0/Qavren.Edge.Ingestion.Tests.exe'
& $exe -explicit only -method Qavren.Edge.Ingestion.Tests.Tier3.NomicStudyTests.Shipping_preset_matches_reference -showLiveOutput
```

To reproduce the host measurements in PowerShell on Windows, use the
Release executable above with the same staged inputs. Run in a fresh
output directory to keep previous reports.

```powershell
$outDir = New-Item -ItemType Directory -Path "artifacts/study-$([guid]::NewGuid())"
foreach ($round in 1..5) {
    $widths = if ($round % 2) { 768, 512 } else { 512, 768 }
    foreach ($mode in 'Vector', 'Hybrid') {
        foreach ($width in $widths) {
            $case = "nomic-$width-$mode"
            $env:QAVREN_EDGE_NOMIC_CASE = $case
            $env:QAVREN_EDGE_NOMIC_OUT = "$outDir/$case-$round.json"
            & $exe -method Qavren.Edge.Ingestion.Tests.Tier3.NomicStudyTests.Evaluate_staged_widths -showLiveOutput *> "$outDir/$case-$round.log"
            if ($LASTEXITCODE -or !(Test-Path $env:QAVREN_EDGE_NOMIC_OUT)) { throw $case }
        }
    }
}
Remove-Item Env:QAVREN_EDGE_NOMIC_CASE, Env:QAVREN_EDGE_NOMIC_OUT
```

## Verification

```powershell
dotnet run --project embeddings/tests/Qavren.Edge.Embeddings.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project embeddings/tests/Qavren.Edge.VectorData.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Onnx.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

Check `PoolerTests`, `GeneratorTests`, `PresetCatalogueTests`, `ProfileDriftTests` and `ProjectionGuardTests`. Run the new real-model cases with the staged Nomic assets and confirm they executed. The ordinary MiniLM lane cannot validate a Nomic width.

[Roadmap and shared checks](README.md)
