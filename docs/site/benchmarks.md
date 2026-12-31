# Benchmarks

The suite ships one BenchmarkDotNet project,
[`benchmarks/Qavren.Edge.Benchmarks`](https://github.com/qavren-oss/qavren-edge/tree/main/benchmarks/Qavren.Edge.Benchmarks),
that measures what a consumer of the packages gets. Every benchmark composes the
container the way the guides do (`services.AddQavrenEdge(...)` with
`UseSqliteNative()`, `AddSqlite`, `AddVectorStore`, `AddIngestion`,
`AddOnnxEmbeddings`, `AddOnnxChat`) and calls only public API. The inputs are
synthetic and generated from one fixed seed, so two runs measure the same bytes.

## What is measured

| Area | Benchmark | What it measures, and why |
|---|---|---|
| SQLite | `VecKnnBenchmarks.Knn10` | A `vec0` k-nearest-neighbour query (`k = 10`, 384 dimensions, cosine) over 1 000, 10 000 and 100 000 rows. `vec0` scans every row, so this is the cost of one vector query as the corpus grows. It runs at two `chunk_size` values: 256, the vector store's default, and 1 024, sqlite-vec's own default. The shipped default had not been benchmarked before this suite. |
| SQLite | `FtsMatchBenchmarks.MatchTop10` | An FTS5 `MATCH` for one term, top 10 by `bm25`, over the same row counts. About 0.6% of rows match. This is the keyword half of hybrid search. |
| SQLite | `VecInsertBenchmarks.InsertBatch` | 1 000 and 10 000 vectors inserted into an empty `vec0` table inside one transaction, at both chunk sizes. This is what a bulk load costs. |
| Vector store | `VectorSearchBenchmarks` | `SearchAsync` and `HybridSearchAsync` (reciprocal rank fusion of the vector and keyword candidates) over 10 000 records, top 10, each with and without a LINQ filter on an indexed property that the store pushes into SQL. `HybridExplained` runs the same unfiltered query with per-lane ranks and contributions. |
| Ingestion | `IngestionBenchmarks` | Over a 200-document Markdown corpus: the plain-text and Markdown extractors, the plain, heading and token-window chunkers, content hashing, and the whole pipeline re-run over the unchanged corpus. |
| Embeddings | `TokenizerBenchmarks.Encode32`, `EmbeddingBenchmarks.Generate` | WordPiece encoding of 32 short sentences, and `GenerateAsync` with the int8 MiniLM preset for batches of 1, 8 and 32 sentences. Reported as sentences and tokens per second. Needs the model; see below. |
| Chat | `ChatBenchmarks` | One turn with the Qwen3 0.6B int4 preset on a 120-token prompt, answering with 1 token (prompt processing) and with 64 tokens. Decode speed is `63 / (T64 - T1)` tokens per second. Needs the model. |

Two details affect how to read the ingestion numbers. The chunkers count tokens
with the real WordPiece code over a vocabulary generated from the corpus, so each
corpus word is one token and no model download is needed. The pipeline's
embedding generator is a deterministic hash rather than the ONNX model, so the
ingestion rows measure extraction, chunking, hashing and state; the Embeddings
rows measure the encoder on its own. The re-run embeds nothing in either case.
During setup the suite counts how often the source is opened in the re-run:
200 opens for 200 unchanged files. That measurement backs the "one read per
file" claim in the root README.

## Why the numbers depend on the CPU class

The embedding and chat models are int8 and int4 graphs, and ONNX Runtime runs
their integer arithmetic on whichever kernels the CPU offers. AVX2's u8s8 path
is one class, AVX-512 VNNI another, and ARM NEON (every phone, every Apple
Silicon Mac) a third. They differ in speed and in numerics: AVX2 saturates
where VNNI and NEON do not, which is why the tier-3 tests calibrate their
tolerance per class. A number on this page is a number for one kernel class on
one machine. It says nothing about "x64" or "arm64" in general, and nothing
about a phone. Hosted CI runners are a mix of classes, so the workflow prints
the CPU and its int8 flags beside every run.

## Running it

Locally, from the repository root (the SQLite benchmarks need the native library
in `foundation/native/artifacts/<rid>`; see
[building the native library](../../foundation/native/README.md)):

```
dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -p:TargetFrameworks=net10.0
dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -p:TargetFrameworks=net10.0 -- --list flat
dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -p:TargetFrameworks=net10.0 -- --filter *VecKnn*
dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -p:TargetFrameworks=net10.0 -- --full
```

`-p:TargetFrameworks=net10.0` keeps the restore to the host framework: the
packages the suite references also target Android, iOS and Mac Catalyst, and
without it `dotnet run` asks for those workloads. The suite passes the same
property to the child build BenchmarkDotNet generates for every benchmark.

The default job is `ShortRun`: 3 warm-ups, 3 iterations, 1 launch. It is fast
and noisy. `--full` uses BenchmarkDotNet's default job, which runs until the
statistics settle. Any other argument goes to BenchmarkDotNet. Reports land in
`artifacts/benchmarks/results/` as JSON and GitHub Markdown.

The Embeddings and Chat classes run only when their model is staged, with the
same variables the tier-3 tests read. Without a model the run prints one line
per skipped area, for example
`skipped: Embeddings (QAVREN_EDGE_MODEL_DIR unset ...)`.

- `QAVREN_EDGE_MODEL_DIR`: a folder holding `onnx/model_qint8_arm64.onnx` and
  `vocab.txt` from `sentence-transformers/all-MiniLM-L6-v2` at revision
  `1110a243fdf4706b3f48f1d95db1a4f5529b4d41`.
- `QAVREN_EDGE_CHAT_MODEL_DIR`: the six files of
  `Arm/qwen3-0-6b-onnx-genai-int4-kquantlast-emb-int4` at revision
  `c1d7bbbbb20630eef24c00d8ad18250bd57b232c`.

The pinned SHA-256 of each file is in
[`benchmarks.yml`](https://github.com/qavren-oss/qavren-edge/blob/main/.github/workflows/benchmarks.yml).

In CI, the
[`benchmarks.yml`](https://github.com/qavren-oss/qavren-edge/blob/main/.github/workflows/benchmarks.yml)
workflow runs the suite on `ubuntu-24.04` and on `macos-15` (arm64, the NEON
class). It runs on manual dispatch only, never on a pull request or a schedule:

```
gh workflow run benchmarks.yml --ref main -f full=false -f models=true
```

Each leg writes its tables to the job summary and uploads
`artifacts/benchmarks/` as the `benchmarks-<os>` artifact.

## Results

All measurements on this page are **desktop and CI host-only** numbers. None is
a phone or tablet measurement, and speed benchmarks do not measure retrieval
ranking quality; ranking quality is evaluated separately in the tier-3
retrieval suite
([`RealModelRetrievalTests.cs`](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/tests/Qavren.Edge.Ingestion.Tests/Tier3/RealModelRetrievalTests.cs)).

First below is the 2026-12-26 post-issue-#36 rerun of `VectorSearchBenchmarks`
on the local Windows Ryzen host. Below it are the four full-suite ShortRun
tables from 2026-09-23 and 2026-09-24 (two local, one per int8 kernel class,
and two from `benchmarks.yml`
[run 35952566540](https://github.com/qavren-oss/qavren-edge/actions/runs/35952566540)).
In all four 2026-09 tables, the **`HybridSearchAsync` + filter row is
historical (measured before the issue #36 `+f.rowid` residual-predicate fix)**;
those rows are retained with an inline label where the original dedicated Mac
Mini or hosted runner instance is unavailable here. Treat every ShortRun table
as indicative: three iterations yield wide 99.9% confidence intervals (`Error`
is half the 99.9% CI).

### Post-issue-#36 vector search rerun — AMD Ryzen 7 5825U (host-only, x64, AVX2)

Host-only rerun on `AMD Ryzen 7 5825U` (8 physical / 16 logical cores, Zen 3,
`x86-64-v3`, `HardwareIntrinsics=AVX2+BMI1+BMI2+F16C+FMA+LZCNT+MOVBE`,
`VectorSize=256`, no AVX-512 VNNI), Windows 11 (`10.0.26300.10253`), .NET SDK
`10.0.401` / runtime `10.0.12`, BenchmarkDotNet `v0.15.8`, `2026-12-26`,
baseline commit `94f8abd`, `Job=ShortRun` (`-c Release -f net10.0 -p:TargetFrameworks=net10.0 -- --filter "*VectorSearch*"`),
10 000 records, top 10. Local report artifacts:
`artifacts/benchmarks/results/Qavren.Edge.Benchmarks.VectorData.VectorSearchBenchmarks-report-{github.md,csv,full.json}`.

| Method | Parameters | Mean | Error (half 99.9% CI) | StdDev | Managed allocated | Measured |
|---|---|---:|---:|---:|---:|---|
| `SearchAsync` | 10 000 records | 19.53 ms | ± 38.93 ms | 2.13 ms | 12.33 KB | yes (host) |
| `SearchAsync` + filter | 10 000 records (`Category == "c3"`) | 15.53 ms | ± 15.76 ms | 0.86 ms | 13.71 KB | yes (host) |
| `HybridSearchAsync` | 10 000 records, 2 keywords | 19.30 ms | ± 8.71 ms | 0.48 ms | 17.62 KB | yes (host) |
| `HybridSearchAsync` + filter | 10 000 records (`Category == "c3"`), 2 keywords | 17.12 ms | ± 1.81 ms | 0.10 ms | 20.55 KB | yes (host, post-#36) |

### AMD Ryzen 7 5825U (host-only, x64, AVX2 — 2026-09-23 baseline)

Host-only run on AMD Ryzen 7 5825U, Zen 3, AVX2 without VNNI, Windows 11,
.NET 10.0.401, 2026-09-23, ShortRun. One run of the full command above with
both models staged. The encode row comes from a re-run of that one class the
same day, after a fix to the throughput column. Other builds were running on
the machine during the run, so this table is noisier than the Apple one. **Note:**
the `HybridSearchAsync` + filter row in this table is **historical (pre-issue-#36)**;
use the 2026-12-26 rerun table above for current filtered hybrid latency on
this host.

| Area | Benchmark | Parameters | Mean | Throughput | Measured |
|---|---|---|---:|---:|---|
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 256 | 0.41 ms | 2.4 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 1 024 | 0.74 ms | 1.4 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 256 | 14.9 ms | 0.67 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 1 024 | 12.7 ms | 0.79 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 256 | 121.7 ms | 0.82 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 1 024 | 115.6 ms | 0.86 M rows/s scanned | yes |
| SQLite | FTS5 MATCH, top 10 | 1 000 rows | 20 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 10 000 rows | 110 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 100 000 rows | 365 µs | | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 256 | 15.5 ms | 64 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 1 024 | 21.4 ms | 47 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 256 | 179.7 ms | 56 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 1 024 | 198.5 ms | 50 000 rows/s | yes |
| Vector store | `SearchAsync` | 10 000 records | 11.5 ms | | yes |
| Vector store | `SearchAsync` + filter | 10 000 records | 10.6 ms | | yes |
| Vector store | `HybridSearchAsync` | 10 000 records | 29.3 ms | | yes |
| Vector store | `HybridSearchAsync` + filter *(historical, pre-#36)* | 10 000 records | 104.1 ms | superseded by 17.12 ms rerun above | historical |
| Ingestion | plain-text extraction | 200 documents | 37.7 ms | 5 300 docs/s | yes |
| Ingestion | Markdown extraction | 200 documents | 42.1 ms | 4 700 docs/s | yes |
| Ingestion | plain chunker | 200 documents | 137 ms | 1 460 docs/s | yes |
| Ingestion | Markdown heading chunker | 200 documents | 156 ms | 1 280 docs/s | yes |
| Ingestion | token-window chunker | 200 documents | 919 ms | 218 docs/s | yes |
| Ingestion | content hash (xxHash128) | 200 documents | 43 µs | 4.7 M docs/s | yes |
| Ingestion | pipeline re-run, unchanged corpus | 200 documents | 59.7 ms | 3 350 docs/s | yes |
| Embeddings | WordPiece encode | 32 sentences | 81 µs | 395 000 sentences/s, 4.9 M tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 1 | 6.7 ms | 150 sentences/s, 1 950 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 8 | 29.2 ms | 274 sentences/s, 3 420 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 32 | 117.1 ms | 273 sentences/s, 3 370 tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 1-token answer | | 939 ms | about 130 prompt tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 64-token answer | | 2 402 ms | 43 decode tokens/s | yes |

### Apple M4 (host-only, arm64, NEON — 2026-09-23 baseline)

Host-only run on Apple M4 (Mac Mini, 16 GB), macOS 27.0, .NET 10.0.401,
2026-09-23, ShortRun. This is the NEON int8 kernel class Apple Silicon and ARM
devices use, measured on a desktop Mac Mini rather than a phone. **Note:** the
`HybridSearchAsync` + filter row below is **historical (pre-issue-#36)**; the
Mac Mini was unavailable for the 2026-12-26 rerun.

| Area | Benchmark | Parameters | Mean | Throughput | Measured |
|---|---|---|---:|---:|---|
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 256 | 0.25 ms | 4.0 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 1 024 | 0.30 ms | 3.3 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 256 | 3.79 ms | 2.6 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 1 024 | 3.68 ms | 2.7 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 256 | 38.9 ms | 2.6 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 1 024 | 38.6 ms | 2.6 M rows/s scanned | yes |
| SQLite | FTS5 MATCH, top 10 | 1 000 rows | 7.8 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 10 000 rows | 21 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 100 000 rows | 170 µs | | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 256 | 7.4 ms | 136 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 1 024 | 10.5 ms | 95 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 256 | 74.8 ms | 134 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 1 024 | 106.5 ms | 94 000 rows/s | yes |
| Vector store | `SearchAsync` | 10 000 records | 3.68 ms | | yes |
| Vector store | `SearchAsync` + filter | 10 000 records | 2.14 ms | | yes |
| Vector store | `HybridSearchAsync` | 10 000 records | 4.29 ms | | yes |
| Vector store | `HybridSearchAsync` + filter *(historical, pre-#36)* | 10 000 records | 14.1 ms | pre-issue-#36; machine unavailable | historical |
| Ingestion | plain-text extraction | 200 documents | 16.3 ms | 12 300 docs/s | yes |
| Ingestion | Markdown extraction | 200 documents | 23.3 ms | 8 600 docs/s | yes |
| Ingestion | plain chunker | 200 documents | 65.3 ms | 3 060 docs/s | yes |
| Ingestion | Markdown heading chunker | 200 documents | 77.2 ms | 2 590 docs/s | yes |
| Ingestion | token-window chunker | 200 documents | 285 ms | 702 docs/s | yes |
| Ingestion | content hash (xxHash128) | 200 documents | 35 µs | 5.7 M docs/s | yes |
| Ingestion | pipeline re-run, unchanged corpus | 200 documents | 13.1 ms | 15 200 docs/s | yes |
| Embeddings | WordPiece encode | 32 sentences | 24 µs | 1.35 M sentences/s, 16.6 M tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 1 | 3.7 ms | 274 sentences/s, 3 560 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 8 | 18.9 ms | 424 sentences/s, 5 300 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 32 | 92.7 ms | 345 sentences/s, 4 250 tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 1-token answer | | 303 ms | about 400 prompt tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 64-token answer | | 791 ms | 129 decode tokens/s | yes |

The chat rows come from a second run of the chat class alone, a few minutes after the rest. The model finished staging on the Mini only after the main run had started.

### GitHub-hosted ubuntu-24.04 (host-only, AMD EPYC 9V74, x64, AVX2 — 2026-09-24 baseline)

Host-only CI run on AMD EPYC 9V74 2.87GHz, Ubuntu 24.04.5 LTS, 4 logical / 2
physical cores, .NET 10.0.401 SDK / 10.0.12 runtime, 2026-09-24, ShortRun, run
[35952566540](https://github.com/qavren-oss/qavren-edge/actions/runs/35952566540).
The workflow reported this leg's int8 kernel flags as `avx2` (AVX2 without
VNNI, the same class as the Ryzen above). A GitHub-hosted runner is shared
hardware, not a dedicated machine, so treat these numbers as indicative.
**Note:** the `HybridSearchAsync` + filter row below is **historical (pre-issue-#36)**.

| Area | Benchmark | Parameters | Mean | Throughput | Measured |
|---|---|---|---:|---:|---|
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 256 | 0.51 ms | 2.0 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 1 024 | 0.51 ms | 2.0 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 256 | 8.20 ms | 1.2 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 1 024 | 8.20 ms | 1.2 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 256 | 85.4 ms | 1.2 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 1 024 | 80.9 ms | 1.2 M rows/s scanned | yes |
| SQLite | FTS5 MATCH, top 10 | 1 000 rows | 18.6 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 10 000 rows | 47 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 100 000 rows | 377 µs | | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 256 | 10.6 ms | 94 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 1 024 | 13.5 ms | 74 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 256 | 103.3 ms | 97 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 1 024 | 137.0 ms | 73 000 rows/s | yes |
| Vector store | `SearchAsync` | 10 000 records | 8.47 ms | | yes |
| Vector store | `SearchAsync` + filter | 10 000 records | 4.96 ms | | yes |
| Vector store | `HybridSearchAsync` | 10 000 records | 9.35 ms | | yes |
| Vector store | `HybridSearchAsync` + filter *(historical, pre-#36)* | 10 000 records | 29.1 ms | pre-issue-#36 hosted run | historical |
| Ingestion | plain-text extraction | 200 documents | 4.9 ms | 41 200 docs/s | yes |
| Ingestion | Markdown extraction | 200 documents | 8.3 ms | 24 000 docs/s | yes |
| Ingestion | plain chunker | 200 documents | 129.8 ms | 1 540 docs/s | yes |
| Ingestion | Markdown heading chunker | 200 documents | 160.2 ms | 1 250 docs/s | yes |
| Ingestion | token-window chunker | 200 documents | 606 ms | 330 docs/s | yes |
| Ingestion | content hash (xxHash128) | 200 documents | 37 µs | 5.4 M docs/s | yes |
| Ingestion | pipeline re-run, unchanged corpus | 200 documents | 25.3 ms | 7 900 docs/s | yes |
| Embeddings | WordPiece encode | 32 sentences | 49 µs | 654 000 sentences/s, 8.1 M tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 1 | 7.3 ms | 137 sentences/s, 1 780 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 8 | 45.6 ms | 175 sentences/s, 2 190 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 32 | 183.9 ms | 174 sentences/s, 2 140 tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 1-token answer | | 1 013 ms | about 120 prompt tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 64-token answer | | 2 265 ms | 50 decode tokens/s | yes |

### GitHub-hosted macos-15 (host-only, Apple M1 virtual, arm64, NEON — 2026-09-24 baseline)

Host-only CI run on Apple M1 (Virtual), macOS Sequoia 15.7.9, 3 logical / 3
physical cores, .NET 10.0.401 SDK / 10.0.12 runtime, 2026-09-24, ShortRun, run
[35952566540](https://github.com/qavren-oss/qavren-edge/actions/runs/35952566540).
This is a virtualized M1 with 3 cores on shared GitHub-hosted hardware, not
the dedicated M4 above, so treat these numbers as indicative. **Note:** the
`HybridSearchAsync` + filter row below is **historical (pre-issue-#36)**.

| Area | Benchmark | Parameters | Mean | Throughput | Measured |
|---|---|---|---:|---:|---|
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 256 | 0.53 ms | 1.9 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 1 000 rows, chunk 1 024 | 0.51 ms | 2.0 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 256 | 7.31 ms | 1.4 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 10 000 rows, chunk 1 024 | 8.67 ms | 1.2 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 256 | 84.9 ms | 1.2 M rows/s scanned | yes |
| SQLite | vec0 KNN, k = 10 | 100 000 rows, chunk 1 024 | 82.3 ms | 1.2 M rows/s scanned | yes |
| SQLite | FTS5 MATCH, top 10 | 1 000 rows | 15.4 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 10 000 rows | 42 µs | | yes |
| SQLite | FTS5 MATCH, top 10 | 100 000 rows | 371 µs | | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 256 | 12.3 ms | 82 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 1 000 rows, chunk 1 024 | 12.9 ms | 77 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 256 | 105.3 ms | 95 000 rows/s | yes |
| SQLite | vec0 insert, one transaction | 10 000 rows, chunk 1 024 | 151.6 ms | 66 000 rows/s | yes |
| Vector store | `SearchAsync` | 10 000 records | 8.98 ms | | yes |
| Vector store | `SearchAsync` + filter | 10 000 records | 5.09 ms | | yes |
| Vector store | `HybridSearchAsync` | 10 000 records | 9.99 ms | | yes |
| Vector store | `HybridSearchAsync` + filter *(historical, pre-#36)* | 10 000 records | 26.9 ms | pre-issue-#36 hosted run | historical |
| Ingestion | plain-text extraction | 200 documents | 43.4 ms | 4 600 docs/s | yes |
| Ingestion | Markdown extraction | 200 documents | 49.5 ms | 4 000 docs/s | yes |
| Ingestion | plain chunker | 200 documents | 168.3 ms | 1 190 docs/s | yes |
| Ingestion | Markdown heading chunker | 200 documents | 192.5 ms | 1 040 docs/s | yes |
| Ingestion | token-window chunker | 200 documents | 745 ms | 268 docs/s | yes |
| Ingestion | content hash (xxHash128) | 200 documents | 60 µs | 3.3 M docs/s | yes |
| Ingestion | pipeline re-run, unchanged corpus | 200 documents | 20.0 ms | 10 000 docs/s | yes |
| Embeddings | WordPiece encode | 32 sentences | 58 µs | 555 000 sentences/s, 6.8 M tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 1 | 12.8 ms | 78 sentences/s, 1 020 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 8 | 80.2 ms | 100 sentences/s, 1 250 tokens/s | yes |
| Embeddings | `GenerateAsync`, int8 MiniLM | batch 32 | 398 ms | 80 sentences/s, 990 tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 1-token answer | | 1 020 ms | about 120 prompt tokens/s | yes |
| Chat | Qwen3 0.6B int4, 120-token prompt, 64-token answer | | 2 424 ms | 45 decode tokens/s | yes |

### What the runs show

- **vec0 chunk size (SP2 item 11).** On both machines the shipped 256 and
  sqlite-vec's 1 024 give the same query cost within noise at 10 000 and
  100 000 rows. 256 is ahead at 1 000 rows. On insert 256 is ahead on both
  machines, and clearly so on the M4 (about 135 000 rows/s against 94 000). The
  measurements back the shipped default of 256.
- **KNN cost is linear.** Past 10 000 rows a query scans about 2.6 million
  384-dimension rows per second on the M4 and about 0.8 million on the Ryzen.
  At 100 000 rows that is 39 ms and 116 to 122 ms per query.
- **Filtered hybrid search (issue #36 fix).** In the historical 2026-09-23/24
  tables, a LINQ filter left `SearchAsync` faster or unchanged while making
  `HybridSearchAsync` 2.7 to 3.6 times slower (`14.1 ms` vs `4.29 ms` on M4,
  `104.1 ms` vs `29.3 ms` on Ryzen), because the keyword lane's filter was
  pushed as an FTS5 rowid lookup and SQLite re-evaluated `MATCH` per candidate
  row. Issue #36 kept `+f.rowid` as a residual predicate. On the 2026-12-26
  Ryzen 7 5825U rerun (`94f8abd`), `HybridSearchAsync` + filter measures
  `17.12 ms ± 1.81 ms` against `19.30 ms ± 8.71 ms` unfiltered (`0.88x` ratio).
- **The token-window chunker costs 3.5 to 6 times** as much as the plain and
  heading chunkers on the same documents.
- **Encoder batching.** Throughput peaks at batch 8 on both machines: 424
  sentences/s on the M4 and 274 on the Ryzen. Batch 32 is no faster than
  batch 8, and on the M4 it is slower.
- **Chat.** The decode rate is `63 / (T64 - T1)`. That is about 129 tokens per
  second on the M4 (`63 / (791 - 303)` ms) and 43 on the Ryzen
  (`63 / (2 402 - 939)` ms). The client's own `ChatTurnStatus` agreed: 127.9
  and 43.9 tokens per second, with a time to first token of 370 ms and 929 ms.
  The M4 decodes about three times as fast as the Ryzen.
- **One read per file** held on both machines. The unchanged re-run opened each
  of the 200 files exactly once and embedded nothing.
- **Hosted vs local.** Both hosted legs land closer to the local Ryzen than to
  the local M4 on every one of the KNN, embedding and chat rows — including
  the macOS leg, whose virtual M1 is slower than the dedicated M4 above. At
  100 000 rows, KNN scans 1.2 M rows/s on both hosted legs (80.9-85.4 ms),
  between the Ryzen's 0.8 M rows/s (115.6-121.7 ms) and the M4's 2.6 M rows/s
  (38.6-38.9 ms) but numerically nearer the Ryzen. Encoder batch-8 throughput
  is 175 sentences/s on hosted ubuntu and 100 sentences/s on hosted macOS,
  against the Ryzen's 274 and the M4's 424. Chat decode is 50 tokens/s on
  hosted ubuntu and 45 on hosted macOS, against the Ryzen's 43 and the M4's
  129. The chunk-size and token-window-chunker findings above hold on both
  hosted legs (256 ties or wins on KNN and clearly wins on insert; the
  token-window chunker still costs 3.8-4.7x the plain/heading chunkers), and
  the hybrid-filter finding holds in direction (`SearchAsync` unaffected or
  faster with a filter, `HybridSearchAsync` 2.7-3.1x slower) though the
  multiplier is smaller than the 3.3-3.6x seen locally — plausibly hosted
  noise, since the hosted error columns are frequently larger than the means
  they attach to.

## Conversation cache study

**Keep the single entry.** A second generator saved prefill time on a
return to A after B. Both presets failed the greedy output check on
some hits in the original study, including single-entry hits. Both exceeded
the 2 GiB process limit at 4,096 tokens with two slots. No multi-entry option ships.

### Reproduce the measurements

Use the verified preset directories for Qwen3 0.6B int4
(`c1d7bbbbb20630eef24c00d8ad18250bd57b232c`) and Llama 3.2 1B Instruct
int4 (`333c515af8b9355011c0b295c4356c9c24b463ff`). Set
`QAVREN_EDGE_CHAT_MODEL_DIR` to the matching local bundle before running
each preset. The study uses no downloads.

```powershell
$project = 'benchmarks/Qavren.Edge.Benchmarks'
dotnet build $project -c Release -p:TargetFrameworks=net10.0
$preset = 'qwen'  # or 'llama' with its own staged directory
foreach ($order in @((0,1,2), (2,0,1), (1,2,0))) {
    foreach ($context in 1024,4096) {
        foreach ($slots in $order) {
            dotnet "$project/bin/Release/net10.0/Qavren.Edge.Benchmarks.dll" --chat-cache $preset $context $slots
        }
    }
}
```

Each process warms one model, then starts each sequence with empty slots.
Zero disables caching. One uses the existing single-entry cache. For
two slots the harness simulates least-recently-used eviction by routing
the fixed sequences through two single-entry clients, strictly serially.
The host has only one cache-drop callback, so the harness disposes both
clients explicitly. This setup cannot test production pressure handling.

The harness measures the last turn of each sequence with sampling disabled
and a six-token output cap. It rejects reduced history, interrupted turns,
unexpected hits and leaked leases. On a hit it compares the output with
two fresh runs of the same history. `split_matches` compares the token IDs
of the re-encoded prompt, answer text and suffix with the whole prompt.
It cannot establish the original native token sequence. Check `parity` in
the final line even on a clean exit. False records a mismatch and allows
the rest of the study to run. With no hits there is no parity comparison.

### Host results

These timings predate the [single-entry fix](#single-entry-fix).

Windows x64, Ryzen 7 5825U, .NET 10.0.12, ONNX Runtime 1.30.0 and
GenAI 0.15.2. Results are medians of three fresh processes per setting.
One extra cache-disabled Qwen3 process at 4,096 tokens stalled after
printing its final zero-lease summary. We excluded that attempt and
reran it in a new process. The cause remains unknown.

For A–B–A, context is allocated capacity. Appended counts actual prefill
tokens. First is time to first token. Tail includes remaining decoding and
turn overhead. RSS is process working set after the turn. Peak includes
warm-up and all sequences. Post is working set two seconds after the last
sequence with the model still loaded. Memory is in MiB.

| Preset | Context | Slots | Appended | First ms | Tail ms | RSS | Peak | Post |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Qwen3 | 1024 | 0 | 110 | 422 | 109 | 867 | 975 | 870 |
| Qwen3 | 1024 | 1 | 110 | 489 | 123 | 1093 | 1167 | 871 |
| Qwen3 | 1024 | 2 | 17 | 75 | 105 | 1319 | 1383 | 873 |
| Qwen3 | 4096 | 0 | 302 | 1232 | 131 | 897 | 1152 | 899 |
| Qwen3 | 4096 | 1 | 302 | 1406 | 127 | 1792 | 1983 | 904 |
| Qwen3 | 4096 | 2 | 17 | 88 | 121 | 2690 | 2865 | 904 |
| Llama | 1024 | 0 | 137 | 970 | 175 | 1334 | 1533 | 1339 |
| Llama | 1024 | 1 | 137 | 971 | 172 | 1399 | 1533 | 1343 |
| Llama | 1024 | 2 | 17 | 126 | 166 | 1464 | 1533 | 1346 |
| Llama | 4096 | 0 | 329 | 2240 | 186 | 1366 | 1577 | 1388 |
| Llama | 4096 | 1 | 329 | 2388 | 193 | 1626 | 1817 | 1393 |
| Llama | 4096 | 2 | 17 | 124 | 169 | 1883 | 2050 | 1388 |

A–A hit with either cache. Only two slots hit on A–B–A. A–B–C–A
rebuilt despite a compatible prefix. Editing the history or replacing
a synthetic retrieved message broke the prefix and forced full prefill.
These cases test the default RAG message positions without running search.
Across 180 measured turns, the re-encoded IDs matched on all 36 hits
and both fresh outputs always agreed. Cached text differed on 27 hits
(9 of 12 single-slot and 18 of 24 two-slot). Only Qwen3 at 4,096
matched on every hit. The following checks separate missing keys from batching effects.

Returning to A saved 414 to 2,264 ms (85–95%).
The largest slowdown elsewhere was 12.7% (Qwen3, 4,096 tokens,
`evicted`), against a 10% limit. The screen required at least 100 ms
and 20% savings, matching output, at most 2 GiB peak and at most
192 MiB extra peak over one slot. Both presets crossed the incremental
limit at 4,096 tokens.

### Check native token replay

With the same staged preset, run this separate check outside the timing loop.

```powershell
dotnet "$project/bin/Release/net10.0/Qavren.Edge.Benchmarks.dll" --chat-cache $preset 1024 native
```

Use either 1024 or 4096. The check takes the first six generated IDs
directly from GenAI. After appending the follow-up suffix it checks the
entire native sequence against the rendered prompt. New generators then
receive those same IDs all at once, in two chunks, or with the assistant
tokens fed one at a time. A nonzero exit indicates a failed comparison
or invalid run. No text or token IDs are printed.

On the Windows host, all four model/context combinations had identical
native input sequences and repeatable fresh output across the three
input patterns. In the original run only Qwen3 at 4,096 matched after
generating the first answer and reusing that generator. The comparison
bypasses the client's cache lookup and history reduction.

#### Last answer token · Windows x64, 2026-12-28

The same `native` command now checks the key tensor for the last answer
token immediately after the follow-up prefill. On the pinned CPU graphs,
`empty_key_heads` counts layer-zero heads with an all-zero vector at
that position. Each fresh replay must have zero empty heads there. The
control generates the same first answer, rewinds one token and supplies
that token with the suffix. It checks the full token sequence again.
The extra tensor reads and control run are outside the timing loop.

| Preset | Context | Prompt tokens | Empty heads on reuse | Greedy output matched fresh | Empty heads in control | Control matched fresh |
| --- | ---: | ---: | ---: | --- | ---: | --- |
| Qwen3 | 1,024 | 110 | 8/8 | No | 0/8 | Yes |
| Qwen3 | 4,096 | 302 | 8/8 | Yes | 0/8 | Yes |
| Llama 3.2 | 1,024 | 137 | 8/8 | Yes | 0/8 | Yes |
| Llama 3.2 | 4,096 | 329 | 8/8 | Yes | 0/8 | Yes |

All four commands exited 1 because the key rows were empty, even when
the six greedy output tokens matched. Llama's text comparison changed
between runs. The key check catches a gap that text alone can miss.

In GenAI 0.15.2, [generation](https://github.com/microsoft/onnxruntime-genai/blob/v0.15.2/src/generators.cpp#L854-L887)
selects a token after computing logits. The next
[append](https://github.com/microsoft/onnxruntime-genai/blob/v0.15.2/src/generators.cpp#L678-L681)
evaluates the supplied suffix. The results are consistent with the last
selected token missing its evaluation. The `native` command still tests
that raw GenAI path. Use capacity `1` to exercise the client fix.

#### Repeated turns · Windows x64, 2026-12-29

A separate CPU probe at 1,024 tokens compared up to three follow-ups
per conversation. Without the replay control, all 12 appends after a
capped answer had eight empty heads at the boundary. None of the four
appends after a natural end of sequence had that gap. One Llama history
stopped early when the rendered prefix changed. We excluded it from
that point onward, as the client would rebuild.

Replaying the last token filled the checked row on all 18 control
appends. It still did **not** guarantee identical output. In three
fresh processes per preset, we compared six-token replies on turns
two through four against identical prompt IDs fed in one batch, in
two batches split immediately before the last answer token, and in
the same batches as the replay control. The two-batch output matched
the single batch every time. Matching the control's batch boundaries
reproduced its output every time, including the Qwen3 turn-three
difference in all three runs. The empty row and sensitivity to batch
boundaries need separate checks.

### Single-entry fix

On a hit with a nonempty suffix, the client now replays a pending
answer token with the suffix. It rewinds one position first, preserving
the sequence length and IDs. `PromptTokensAppended` counts only the new
suffix. A rejected rewind follows the existing full-prompt rebuild path.
If CPU generation ends without extending the sequence, the decoder
no longer emits or counts the previous token again.

On 2026-12-29, one Windows x64 run of `--chat-cache` with capacity `1`
per preset and context checked the same six-token follow-up. All four
runs matched the re-encoded prompt IDs and released every lease.
A separate probe using the client’s native generator checked layer-zero
keys and replayed the same IDs on a fresh generator.

| Preset | Context | Empty heads out of 8 | Matched fresh, same batches | Matched fresh, one batch |
| --- | ---: | ---: | --- | --- |
| Qwen3 | 1,024 | 0 | Yes | Yes |
| Qwen3 | 4,096 | 0 | Yes | Yes |
| Llama | 1,024 | 0 | Yes | No |
| Llama | 4,096 | 0 | Yes | Yes |

The matching batches were the original prompt, each of the first five
answer tokens separately, then the sixth token with the suffix. For
Llama at 1,024, even a fresh generator produced different greedy output
when given those batches instead of one. Set `options.EnableConversationCache = false`
in `AddOnnxChat` for full prefill each turn. These host checks do not
establish mobile memory or pressure behavior.

### Memory accounting

Count model weights once (461 MiB for Qwen3 or 1,168 MiB for Llama).
Add the workspace and app reserve (192 MiB each), then one KV allocation
per generator, including the active one. The single-generator budget also
checks any measured peak plus reserve. KV bytes scale with allocated
tokens × layers × 2 × KV heads × head size × bytes per element.

At 1,024 and 4,096 tokens, the two-byte estimate gives 112 and 448 MiB
for Qwen3, 32 and 128 MiB for Llama. Both pinned graphs declare float32
past keys. At four bytes those numbers become 224 and 896 MiB, 64 and
256 MiB. Adding the second slot increased A–B–A working set by
225.8 and 897.6 MiB for Qwen3, 64.8 and 257.4 MiB for Llama. The
remainder includes generator overhead and process noise. Working set
alone cannot bound native allocations on a phone.

A–B–A retained zero, one or two leases according to capacity. Explicit
client disposal left zero leases within 112.06 ms (limit 250 ms).
Median post-run working sets for one and two slots differed by at most
4.4 MiB (limit 64 MiB). This measures idle cleanup. Thermal and pressure
readings were unavailable. Mobile memory limits, lifecycle eviction and
cross-conversation isolation remain unverified.

## Foreground transfer replay

Stage the pinned MiniLM L6 v2 int8 and Qwen3 0.6B int4 manifests in
`QAVREN_EDGE_MODEL_DIR` and `QAVREN_EDGE_CHAT_MODEL_DIR` respectively.
Keep the original filenames and directory layout. From the repository root run

```powershell
dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -- --foreground-resume
```

The command uses a file-backed HTTP handler with no network access. It
cancels the real foreground provisioners after 25% and 75% of the largest
file, rebuilding the service provider between attempts. It checks each
new plan and range offset, rejects premature readiness, hashes every
published file and reopens with requests forbidden.

On Windows x64 (Ryzen 7 5825U, .NET 10.0.12) three runs gave identical
body byte counts. Elapsed time is the median in milliseconds through
publication, including host setup and immediate retries. The first MiniLM
case includes cold startup. These timings measure local replay only.

| Bundle | HTTP behavior | Completed bytes | Repeated bytes | Retries | Elapsed ms |
| --- | --- | ---: | ---: | ---: | ---: |
| MiniLM | Uninterrupted | 23,257,561 | 0 | 0 | 202 |
| MiniLM | 206 | 23,257,561 | 0 | 2 | 61 |
| MiniLM | 200 on resume | 23,257,561 | 23,026,052 | 2 | 74 |
| Qwen3 | Uninterrupted | 495,088,583 | 0 | 0 | 924 |
| Qwen3 | 206 | 495,088,583 | 0 | 2 | 899 |
| Qwen3 | 200 on resume | 495,088,583 | 483,328,000 | 2 | 1,340 |

The two retries are scripted. No physical suspension, OS scheduling,
network throughput or user interaction is measured.

### Pixel foreground transfers

On 2026-12-29 a Pixel 10 Pro XL running Android 17 (API 37, build
`CP4A.261205.008.B3`, arm64, 4 KiB pages) ran the same two provisioners
in an isolated Debug app. A loopback server over USB served the pinned
files. The server paced the largest file in each bundle for about a
minute to leave time for the interruptions. Timings compare these runs
only. The first Qwen3 baseline encountered an activity stop and was
excluded. A clean installation supplied the replacement.

Each of these six runs used fresh private no-backup storage, one scripted approval
and one attempt per file. Elapsed time includes setup and pauses through
publication. We checked all lengths and SHA-256 digests again, then
reopened with a fresh provider that rejected all HTTP requests.

| Model | Completed bytes per run | Uninterrupted ms | Two Home cycles ms | Two confirmed freezes ms |
| --- | ---: | ---: | ---: | ---: |
| MiniLM | 23,257,561 | 59,919 | 60,127 | 59,980 |
| Qwen3 | 495,088,583 | 64,967 | 69,286 | 73,220 |

Home stopped the activity near 25% and 75% of the largest file. Across
both Home-only runs Android reported `isFrozen=false` and bytes kept
arriving. For the controlled runs, the harness froze only the test
process after Home, confirmed `isFrozen=true` twice at least four seconds
apart, then unfroze it and brought it back. Each interrupted run had two
scripted returns and no manual download retries.

| Largest file | First frozen length in bytes | Second frozen length in bytes |
| --- | ---: | ---: |
| MiniLM graph | 6,553,600 | 18,104,320 |
| Qwen3 weights | 137,871,360 | 380,846,080 |

The partial lengths held steady during each freeze. No ready marker
appeared while frozen. Server writes continued into buffers, so counting
server bytes alone would overstate on-device progress. All six transfers
completed with HTTP 200 from offset zero for each file, no repeated bytes
and one final ready marker. Each process survived its two interruptions.

#### Force-stop and explicit retry

A separate test paced the largest file for about 25 seconds. The harness
force-stopped only the test app twice, near 25% and 75%, and checked
the retained file with the process gone. On each scripted relaunch the
app requested a new plan and explicitly approved a retry. Times run from
the first approval to publication, including both stops and restarts.
This timing is independent of the slower freeze trial.

| Model | HTTP 206 offsets in bytes | Server body bytes | Excess bytes | Elapsed ms |
| --- | --- | ---: | ---: | ---: |
| MiniLM | 5,898,240 and 17,448,960 | 25,289,177 | 2,031,616 | 31,543 |
| Qwen3 | 124,354,560 and 365,117,440 | 533,935,047 | 38,846,464 | 35,707 |

All four ranges started at the saved file length, and each new plan
accounted for the retained bytes. No partial bundle was marked ready.
Both final bundles passed the digest and offline checks. Excess bytes
count successful server body writes above bundle size, including writes
buffered before disconnect. They are not a measure of carrier billing.
The remaining-byte estimate cannot guarantee a data cap.

These tests did not cover OS eviction, reboot, network switching,
authentication, long disconnections or an OS-managed job.

### iOS simulator foreground transfers

On 2026-12-29 an isolated iPhone 17 simulator on the Mac mini ran the
same two pinned bundles over loopback. The Debug app used iOS 27.3,
Xcode 27.3, .NET SDK 10.0.401 and `MtouchLink=None`. Each number is one
run from first approval to publication, including interruptions.

| Model | Bundle bytes | Uninterrupted ms | Two process pauses ms | Two relaunches ms |
| --- | ---: | ---: | ---: | ---: |
| MiniLM | 23,257,561 | 17,713 | 21,934 | 23,766 |
| Qwen3 | 495,088,583 | 17,943 | 23,048 | 23,424 |

Near 25% and 75% of the largest file, the harness stopped just the app
process with `SIGSTOP` and confirmed its partial file held steady for
2.5 seconds before `SIGCONT`. Both paused transfers finished on the
original connections with zero excess body bytes.

In separate runs the harness terminated the app twice with `simctl` and
explicitly approved each retry on relaunch. Each HTTP 206 offset matched
the saved partial length. Qwen3 also reused its completed 331,869-byte
graph. Excess bytes measure server writes above bundle size.

| Model | HTTP 206 offsets in bytes | Server body bytes | Excess bytes |
| --- | --- | ---: | ---: |
| MiniLM | 5,816,320 and 17,367,040 | 23,486,937 | 229,376 |
| Qwen3 | 124,108,800 and 365,608,960 | 497,398,727 | 2,310,144 |

All six runs published one ready marker, verified every file length and
digest, then reopened the bundle with HTTP refused. These controlled
pauses and relaunches establish foreground recovery only. Actual iOS
suspension, eviction and background transfers on hardware remain untested.

## SQLite maintenance study

Run the opt-in workload on disposable, plain databases.

```powershell
dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -p:TargetFrameworks=net10.0 -- --sqlite-maintenance
```

Each run inserts 8,192 seeded 384-dimensional vectors in 256-row vec0 chunks
and matching FTS5 documents. It updates every seventh pair and deletes interleaved
rows to reach each target occupancy. A truncate checkpoint, a `VACUUM INTO` copy
and a separate fresh vec0 and FTS build all use the same surviving data. The
command fails on any difference in row IDs, vector bytes, document text, the
`cobalt` FTS matches or the top ten IDs and distances for a fixed query.

### Windows x64, Ryzen 7 5825U, 2026-12-27

Median of 15 warm queries after one warmup per phase. Extra bytes are the
sampled peak above scratch directory size at the start of each operation,
including its output and sidecars. Sampling requests a 2 ms delay and can miss
short spikes or files outside that directory. Allow additional disk headroom.
One run is shown. A second produced identical row counts, file sizes and free
page counts.

| Target % | Phase | Rows | Main bytes | WAL bytes | Free pages | KNN ms | Extra bytes |
|---:|---|---:|---:|---:|---:|---:|---:|
| 90 | churn | 7380 | 16912384 | 11486592 | 33 | 7.431 | 11486592 |
| 90 | checkpoint | 7380 | 16945152 | 0 | 33 | 11.585 | 32768 |
| 90 | vacuum | 7380 | 16576512 | 0 | 0 | 12.188 | 16577536 |
| 90 | rebuild | 7380 | 15310848 | 0 | 0 | 10.758 | 15310848 |
| 50 | churn | 4100 | 16912384 | 13950352 | 422 | 12.208 | 13950352 |
| 50 | checkpoint | 4100 | 16945152 | 0 | 422 | 10.097 | 32768 |
| 50 | vacuum | 4100 | 14942208 | 0 | 0 | 10.575 | 14943232 |
| 50 | rebuild | 4100 | 8888320 | 0 | 0 | 7.121 | 8930848 |
| 10 | churn | 820 | 16912384 | 16381152 | 814 | 11.803 | 16381152 |
| 10 | checkpoint | 820 | 16945152 | 0 | 814 | 9.852 | 32768 |
| 10 | vacuum | 820 | 13447168 | 0 | 0 | 9.238 | 13448192 |
| 10 | rebuild | 820 | 2060288 | 0 | 0 | 1.206 | 2060288 |

Checkpointing clears the WAL. Vacuum reclaims free pages while sparse vec0
chunks still occupy space. With 820 rows, the fresh build used 2.06 MB against
13.45 MB for vacuum. The rebuild also recreated FTS. These figures describe
the combined database and exclude model inference, staging and recovery costs.
Device measurements are still needed before choosing a
maintenance operation. Backup performs no compaction.

A separate `IndexMigrationTests.Sparse_rebuild_preserves_exact_rows_fts_and_knn_while_packing_vector_chunks`
test exercises the managed staging path on a smaller deterministic corpus.
With 52 survivors from 512 documents it went from two allocated vec0 chunks
to one. Keys, text, vector bytes, 26 FTS hits and ten nearest-neighbour keys
matched while a reader retained the prior generation. Both generations still
occupy space until eligible storage is explicitly reclaimed.

## Retrieval quality evaluation (tier 3)

Speed benchmarks measure throughput and allocation. Ranking quality is measured
separately over the versioned evaluation corpus in
`ingestion/tests/fixtures/retrieval-eval.json` (revision `2026-12-26.1`, 32
documents across 8 sources, 23 queries split into `dev` and `held_out` across
10 query classes) and the model-free parity fixture in
`ingestion/tests/fixtures/retrieval-hand-ranked.json`.

### Running the evaluation suite

Run the deterministic fixture validator, hand-ranked metric parity checks and
RAG citation replay suite without staging any model:

```powershell
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project chat/tests/Qavren.Edge.Rag.Tests -c Release -p:TargetFrameworks=net10.0
```

To execute the real-model evaluation matrix locally, stage the pinned
`sentence-transformers/all-MiniLM-L6-v2` files (`onnx/model_qint8_arm64.onnx`
and `vocab.txt` at revision `1110a243fdf4706b3f48f1d95db1a4f5529b4d41`), point
`QAVREN_EDGE_MODEL_DIR` at that folder, opt in to tier 3, and set an output
path for the JSON report:

```powershell
$env:QAVREN_EDGE_TIER3 = '1'
$env:QAVREN_EDGE_MODEL_DIR = 'C:\temp\qedge-minilm'
$env:QAVREN_EDGE_EVAL_OUT = 'artifacts\eval\retrieval-baseline.json'
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0 -- -class Qavren.Edge.Ingestion.Tests.Tier3.RealModelRetrievalTests -class Qavren.Edge.Ingestion.Tests.Tier3.Tier3RetrievalEvaluationTests
```

### Report format and metric definitions

`embeddedTokens` sums the ingestion runs' embedding token counts per
configuration. Compare only completed configurations on the same fixture
revision and tokenizer. The current text and Markdown fixtures do not
estimate DOCX or CSV retrieval quality.

`RetrievalEvaluationRunner` ingests each configuration into its own fresh
SQLite database, runs `PRAGMA wal_checkpoint(TRUNCATE)` before measuring file
size, and writes a JSON report containing only stable IDs, ranks, numeric
scores and provenance metadata (no document prose, query strings, credentials
or local file paths):

- **Passage view:** credits the highest-graded unmatched normalized anchor per
  in-scope hit (`grade` 2 for primary evidence, `grade` 1 for supporting or
  near-duplicate evidence), breaking equal-grade ties by ordinal anchor ID.
  Duplicate hits earn zero gain and consume their rank.
- **Document view:** collapses hits to the first occurrence of each
  `(sourceId, documentId)` pair using that document's maximum accessible grade.
- **Aggregates:** macro-averages `Recall@5`, `MRR` and `nDCG@5`
  (`(2^grade - 1) / log2(rank + 1)`) over answerable queries (`19` total: `10`
  `dev`, `9` `held_out`). Unanswerable and empty-scope queries (`4` total) are
  excluded from answerable denominators and reported under `noAnswer` against
  each lane's declared threshold policy (`cosine-distance <= 0.45` for vector,
  `rrf-score >= 0.025` for hybrid). Any out-of-scope hit at any rank fails
  `isolationPassed`.
- **Comparisons:** pairs configurations on identical query sets and reports
  wins, losses, ties, metric deltas and `largestRegressionsByClass`. Missing
  alternate presets appear with `"status": "skipped"`.

### Nomic reference check

Set `QAVREN_EDGE_NOMIC_MODEL_DIR` to a separate local directory containing
the pinned `onnx/model_quantized.onnx` and `vocab.txt` to include the existing
768-wide preset in the matrix. The MiniLM directory stays unchanged.
The optional [width study](https://github.com/qavren-oss/qavren-edge/blob/main/docs/superpowers/plans/2026-12-25-roadmap/09-embedding-widths.md)
runs independently. The preset of `1.0.x` failed its reference comparison
because of the prefix tokenization. The current preset passes it, under a
[new embedding identity](upgrading.md#5-token-ids-now-match-the-reference-tokenizer).
Keep indexes at 768. See [ADR 14](../../embeddings/docs/adr/0014-fixed-output-width.md).

### Host baseline (AMD Ryzen 7 5825U, x64, AVX2, 2026-12-26)

Host-only baseline recorded twice consecutively on `AMD Ryzen 7 5825U`
(Windows 11 `10.0.26300`, .NET SDK `10.0.401` / runtime `10.0.12`, `AVX2`
without VNNI), preset `all-minilm-l6-v2-int8`, Hugging Face revision
`1110a243fdf4706b3f48f1d95db1a4f5529b4d41`, `onnx-v1` embedding revision
prefix `a5639977600d`, `K = 5`, candidate depth `20` on hybrid (`rrf_k = 60`,
weights `1.0 / 1.0`). Both back-to-back runs produced identical per-query
rankings, database byte counts and aggregate scores, with zero scope
violations (`0`) across all configurations. Keep these quality numbers
informational until larger corpora and physical-device runs establish cross-CPU
variance bounds, and never compare desktop query latencies directly against a
phone baseline.

| Configuration | Chunks | DB bytes (post-checkpoint) | Cold query | Warm mean (P50 / P95) | All P-Recall@5 | All P-MRR | All P-nDCG@5 | Dev P-nDCG@5 | Held-out P-nDCG@5 | All Doc-nDCG@5 | No-answer abstained |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `plain-vector` | 33 | 528 384 B | 32.63 ms | 6.84 ms (6.47 / 6.95 ms) | 1.0000 | 0.9737 | 0.9787 | 0.9964 | 0.9590 | 0.9981 | 4 / 4 |
| `plain-hybrid` | 33 | 528 384 B | 17.37 ms | 6.92 ms (6.86 / 7.97 ms) | 1.0000 | 0.9474 | 0.9582 | 0.9945 | 0.9180 | 0.9777 | 4 / 4 |
| `heading-vector` | 38 | 528 384 B | 6.57 ms | 5.75 ms (5.75 / 6.55 ms) | 1.0000 | 1.0000 | 0.9981 | 0.9964 | 1.0000 | 0.9981 | 4 / 4 |
| `heading-hybrid` | 38 | 528 384 B | 6.67 ms | 6.76 ms (6.81 / 8.22 ms) | 1.0000 | 1.0000 | 0.9971 | 0.9945 | 1.0000 | 0.9971 | 4 / 4 |
