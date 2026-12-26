# 05 · Reproducible retrieval quality evaluation

**P1 · Start the baseline before changing ranking or chunking.** Give maintainers evidence to choose between two configurations. Keep this work in the existing test and benchmark projects. No new runtime package or implicit model download.

## 1. Define the fixture and its labels

- [ ] Start from [RealModelRetrievalTests](../../../../ingestion/tests/Qavren.Edge.Ingestion.Tests/Tier3/RealModelRetrievalTests.cs). Retain the original MiniLM top-three and cosine-distance checks as smoke tests. Move reusable, repository-authored examples into a versioned fixture under `ingestion/tests/fixtures`. Keep the externally fetched real-world coverage manifest independent.
- [ ] Give each document a stable source and document ID. Give each query a stable ID, text, optional scope, expected answerability and graded relevant passages identified by document and character ranges or unique text anchors. Avoid chunk keys as labels because chunk boundaries will change. Validate anchors after text normalization.
- [ ] Cover paraphrases, exact identifiers, repeated boilerplate, near duplicates, conflicting versions, similar content in different sources, headings, tables, no-answer queries and empty scopes. Add DOCX and quoted CSV cases with [07](07-structured-chunking.md). Reserve a held-out set for comparing chosen settings. Record label rationale and fixture revision.
- [ ] Fail fast on duplicate IDs, invalid ranges, missing documents, ambiguous anchors, negative grades and answerable queries without accessible evidence. Include a tiny hand-ranked fixture with no model dependency.

## 2. Measure retrieval separately from answers

- [ ] Add a small scoring helper and deterministic tests in `ingestion/tests/Qavren.Edge.Ingestion.Tests`. For passage metrics, a hit qualifies if it contains a labeled anchor within the matching source and document. Credit the highest-graded unmatched anchor per hit, breaking ties by stable anchor ID. A later duplicate earns zero gain and consumes its rank. For document metrics collapse hits to the first occurrence of each source-qualified document and use the highest grade for that document. Report both views separately.
- [ ] For each answerable query compute recall at K as distinct relevant targets found divided by all relevant targets. Reciprocal rank is one divided by the first relevant rank, or zero on a miss. Compute DCG using `(2^grade − 1) / log2(rank + 1)`, divide by ideal DCG at the same K and average by query. Publish K, averaging rules and denominators.
- [ ] Check an example with relevant documents A and C and ranking B, A, C. Recall@2 is 0.5, reciprocal rank is 0.5 and binary nDCG@2 is `(1 / log2(3)) / (1 + 1 / log2(3))`. Add duplicate, tie, empty result and out-of-scope examples. Treat any forbidden result as a failed isolation check regardless of rank.
- [ ] Report no-answer queries separately. Measure false answers and abstention only for a declared threshold or answer policy. In `chat/tests/Qavren.Edge.Rag.Tests` replay labeled sources with the extractive client and fake generated answers. Measure marker resolution, citations to relevant passages and unsupported answers separately. Reserve semantic support judgments for reviewed labels or a validated verifier from [04](04-evidence-status.md).

## 3. Produce comparable runs

- [ ] Reuse the tier-three local model path and file source. Stage the pinned model explicitly. Create a new scratch database per configuration. Record model identity, recipe, dimensions, query and document prefixes, FTS settings, candidate depth, weights, seed, host and commit. Keep the query set and labels identical across runs.
- [ ] Start with plain versus heading chunking and vector versus hybrid search. Change one factor at a time, then compare promising combinations. Add scoped, reduced-width and alternate preset runs only when their inputs are available. Report missing configurations as skipped.
- [ ] Emit per-query IDs, ranks, scores and aggregate metrics to a local JSON artifact. Keep text and credentials out of the report. Compare paired wins, losses and largest regressions by query class. Measure index bytes after a consistent checkpoint, warm and cold latency separately and peak memory on the same machine using the existing benchmark infrastructure. Never compare a desktop measurement directly to a phone baseline.
- [ ] Add deterministic metric and fixture tests to normal CI. Run model evaluations in the existing explicit tier-three lane. Preserve the original opt-in behavior. Document commands, artifact format and baseline under [benchmarks](../../../../docs/site/benchmarks.md).

## Decision criteria

- [ ] Record a baseline twice on the same inputs. Investigate rank or metric differences before comparing features. Choose acceptable quality loss, storage gain and latency limits for each experiment before viewing the held-out results.
- [ ] Require zero scope violations, hand-calculated metric parity and a reproducible baseline. Keep raw quality comparisons informational until the corpus and variance support a stable threshold.

## Verification

```powershell
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project chat/tests/Qavren.Edge.Rag.Tests -c Release -p:TargetFrameworks=net10.0
```

Run once without model variables to exercise the deterministic tests. Then use a shell with `QAVREN_EDGE_MODEL_DIR` pointing to the staged MiniLM files. Set `$env:QAVREN_EDGE_TIER3 = '1'` and repeat the ingestion command. Verify the model cases executed and the report names the expected revision. See [CI staging](../../../../.github/workflows/ci.yml) for the matching assets.

[Roadmap and shared checks](README.md)
