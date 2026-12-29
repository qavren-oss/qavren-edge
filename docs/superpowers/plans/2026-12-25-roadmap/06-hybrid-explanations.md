# 06 · Explain hybrid search scores

**P2 · Following release if capacity permits.** Expose the vector and keyword contributions behind a result for debugging and tuning. Existing Microsoft.Extensions.VectorData callers keep the same results, options and score semantics.

## 1. Lock down fusion behavior

- [x] In `embeddings/tests/Qavren.Edge.VectorData.Tests` extend `RrfFusionTests` with vector-only, keyword-only and two-lane matches. Use known distances, keyword order, unequal weights, an explicit candidate count and a non-default smoothing constant. Preserve the existing `GoldenSqlTests` for ordinary queries.
- [x] Inspect [BuildHybridRrfSql](../../../../embeddings/src/Qavren.Edge.VectorData/EdgeVectorSchema.cs). Both CTEs already compute one-based ranks. The final projection already includes vector distance and BM25. Only the two ranks need additional SQL columns. Keep `+f.rowid` filtering intact to avoid the issue #36 regression.
- [x] Write a test with a vector rank of 2, keyword rank of 1, K of 60 and weights of 2 and 1. Expect contributions `2 / 62` and `1 / 61`. An absent lane has null rank and raw score and contributes zero. A present lane with zero weight still has a rank.

## 2. Add an opt-in result type

- [x] Add a Qavren-specific explained search method on `EdgeVectorStoreCollection<TKey,TRecord>`, usable through the dynamic collection too. Accept the same search inputs, options and cancellation token as hybrid search. Return the ordinary result plus immutable lane details, effective K, weights and candidate count. Preserve the existing MEVD interfaces.
- [x] Document that lower raw vector distance and lower FTS rank values are better for the current query. Fusion uses position, not raw score magnitude. A missing candidate means absent from that lane's candidate set. It says nothing about whether the document contains a particular word.
- [x] In `EdgeVectorSchema` add an internal projection choice without changing the public builder signature. Append the ranks after existing fields and the optional vector. In `EdgeVectorStoreCollection` share option validation, embedding, filter translation, parameter construction, mapping and score threshold logic. Compute contributions from the returned ranks and effective weights. Preserve the SQL fused score as authoritative.
- [x] Handle `DegenerateToKnnAsync` explicitly. A hybrid call without keywords uses `skip + resultIndex + 1` for the vector rank. A RAG retriever that chooses plain vector search instead exposes distance and has no RRF explanation. Avoid a second query, a second embedding call or per-result explanation allocations on the ordinary path.

## 3. Check parity and overhead

- [x] Compare ordinary and explained IDs, scores and included vectors on the same database. Cover multiple pages, thresholds, column restrictions, empty keywords, candidate count caps, scoped filters and cancellation. For tied scores verify membership and the actual ranks returned by the query. Avoid promising stable tie ordering unless both paths explicitly implement it.
- [x] Verify sums within a documented floating-point tolerance and the correct nulls for missing lanes. Run the typed and dynamic paths with and without vector inclusion. Add an explained case to `VectorSearchBenchmarks.cs`. Check allocations and timing for the unchanged baseline with identical native assets.
- [x] Add an example to `embeddings/README.md` that prints ranks and contributions without dumping source records. Use [05](05-retrieval-evaluation.md) for a before-and-after ranking comparison. Keep explanations out of default logs, prompts and citation metadata.

## Verification

```powershell
dotnet run --project embeddings/tests/Qavren.Edge.VectorData.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project embeddings/tests/Qavren.Edge.VectorData.Conformance.Tests -c Release -p:TargetFrameworks=net10.0
```

Also run `dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -p:TargetFrameworks=net10.0 -- --filter '*VectorSearch*'`. Compare with the same run on the parent commit. Investigate any ranking difference, additional query or material regression in ordinary calls.

[Roadmap and shared checks](README.md)
