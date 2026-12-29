# 02 · Safe re-indexing and atomic generation cutover

**P0 for phase A.** Prevent stale vectors from being treated as current. **Later for phase B.** Keep the old index searchable while building its replacement. A generation comprises one physical collection, its state, its embedding configuration and its compatible query generator.

## A1. Establish the failure with a regression test

- [x] Extend `ingestion/tests/Qavren.Edge.Ingestion.Tests/Runtime/RecipeDriftTests.cs` and `Integration/DurabilityTests.cs`. Index two documents with fake generator A. Switch to B with identical dimensions and distinguishable vectors. Make extraction of the second document throw. Run again with the same bytes and a working extractor of the same ID and version.
- [x] Inspect stored vectors, individual state rows, run outcome, failed count and subsequent search hits. [The runner](../../../../ingestion/src/Qavren.Edge.Ingestion/Internal/IngestionRunner.cs) records a failed attempt with the attempted recipe. [Failed is terminal](../../../../ingestion/src/Qavren.Edge.Ingestion/IIngestionPipeline.cs) for unchanged content. Confirm whether old chunks survive and a retry skips them. Also cover `Force`, timestamp skipping and an ordinary failure on a previously unindexed file.
- [x] Suspend after the first window of a multi-window document. Restart the host and inspect reads before resuming. Repeat with a checkpoint failure after vector writes, two sources sharing a collection and a duplicate eligible for vector reuse. Preserve these as tests for both phases.
- [x] Keep two independent regression cases once phase A blocks cross-model writes. The A-to-B request must now fail before the first write. To exercise the failed-checkpoint fix, change the extractor version within A, throw once, then succeed on the same bytes. Confirm the retry updates the retained chunks. Run the A-to-B interruption case against staging once phase B exists.

## A2. Identify compatible data and reject unsafe reads

- [x] In `OnnxIngestionBuilderExtensions.Project` and `ChunkModelProfile` carry a stable embedding identity. Include ordered manifest file names and digests, preprocessing and tokenizer identity, pooling, normalization, prefixes, output width and distance convention. For external generators require an application-supplied revision for managed migration. Never use paths or process-local object hashes.
- [x] Distinguish the collection's embedding identity from the per-document recipe. A heading rules change can dirty documents without changing the vector space. Update `IngestionRecipe`, `RecipeComposition`, `IngestionValidateStartupTask` and the projection tests. Construct a fresh recipe when inputs change because the record caches its hash. Freeze representative hash fixtures.
- [x] Store the active identity and migration status per logical collection using the existing prefixed metadata table where possible. Bind the check to the actual collection and registered query generator. For legacy nonempty data with unknown identity, require a deliberate rebuild or validated import. Never infer compatibility from width alone.
- [x] Before any embedding-space change, reject in-place writes to a populated collection. Offer an explicit rebuild into a separate collection for phase A. Leave the original readable with its original generator. A configured mismatched query must fail before embedding. Cover every managed search entry point and the sample. Document that a caller opening raw physical tables bypasses these checks.
- [x] In `IngestionRunner.RecordFailureAsync` preserve the last successfully indexed recipe and content identity for retained chunks. Track failed attempts separately or mark the row retryable while retained data differs. Change both skip gates, stale counts and donor eligibility together. Preserve suppression of repeated failures on unchanged, never-indexed files. Never copy old vectors into a new embedding space.
- [x] Keep `StrictRecipe` refusal before mutation. Verify same-space recipe changes still re-embed, unchanged reruns write nothing and ordinary donor reuse still works. Document whether retained content is visible as last-known-good during same-space extraction failures.

**Phase A exit.** A failed attempt cannot certify stale chunks. Changing model artifacts under an unchanged preset ID invalidates compatibility. The managed path never serves B queries against A vectors. Live cutover is still unavailable.

## B1. Prepare an isolated generation

- [x] After [01](01-embedding-consent.md) and [03](03-scoped-retrieval.md), add an opt-in migration coordinator beside `IngestionPipeline`. Its plan lists source inventory, target identity, model availability, document count, estimated vector and text storage, index and WAL headroom and free space. Recheck space during staging. Refuse a rebuild if source data is unavailable or headroom is inadequate.
- [x] Add a versioned migration for the generation registry through `IngestionEdgeBuilderExtensions`. Use an explicit application-assigned version beyond the existing pair. Persist a unique generation ID, logical and physical names, profile identity, state, expected predecessor and source checkpoints. Enforce one active generation per logical collection. Use validated generated identifiers and the same `IngestionSchema` and VectorData DDL builders as ordinary creation.
- [x] Define the durable transitions as `Building → Validating → Active → Retired`. A paused build retains its last committed source checkpoint. A validation failure returns it to Building with the failed items still pending. An abandoned build can be cleaned up after confirming that no active or rollback pointer refers to it. Persist the source cursor only after the corresponding writes are durable.
- [x] Resolve each read once to a snapshot containing physical collection, schema and matching keyed query generator. Hold the snapshot through enumeration. Update the ingestion adapter and sample instead of capturing a physical handle at registration. A missing old generator yields an explicit unavailable result. Preserve independent low-level VectorData APIs.
- [x] Serialize writers for the logical collection during migration. Initially refuse concurrent incremental updates, deletion and pruning with a retryable status. Require a stable source snapshot or detect source changes before publication and restage affected documents. Reuse the runner, keyed by staging generation so checkpoints, pruning and donor lookup cannot affect the active one.
- [x] Resume only when the target identity, source inventory and schema still match. Restart after interruption at each write boundary. On mismatch leave the old generation active and require explicit abandonment of the obsolete staging generation.

## B2. Validate, publish and recover

- [x] Check every expected source, failed and stale counts, expected chunk keys, dimensions, data-to-vector row correspondence, FTS consistency and known query hits. A completed run with failed documents cannot pass. Handle empty, unsupported and intentionally removed documents explicitly.
- [x] Under one SQLite write transaction compare the expected predecessor, mark it retired, activate the validated target and persist the new pointer. Check affected rows. Cancellation before commit rolls back. After commit report the committed generation even if cancellation arrives. Reopen and resolve exclusively from durable state.
- [x] Retain the previous generation and model for rollback. Prevent cleanup while a reader still holds a snapshot. If cross-process readers cannot be tracked, restrict cleanup to exclusive maintenance. Allow rollback only while intervening writes can be preserved, otherwise require rebuilding from current sources. Reclaim abandoned tables and model files only after verifying ownership and references.

### Implementation and limits

`IngestionIndex` uses the unique active registry row as the durable pointer.
The original collection is migration-owned. Generated collections are named
`qgi_` plus a validated GUID. The shared state tables already key rows by
collection. A source cursor advances after the runner commits its checkpoints.
Failed validation resets the cursor, preserving successful document checkpoints.
The registry records both expected DDL and the actual SQLite schema digest.

The app supplies an immutable snapshot and explicitly identifies removals.
Local file-sharing locks serialize managed writers per database and prevent
exclusive cleanup during a read. All processes must honor that contract.
Model files remain application-owned. The coordinator never removes them.
The shared ONNX store purges sibling revisions on provisioning. Applications
need independent copies when reusing a model ID.
See [host evidence and open checks](STATUS.md#plan-02b--generation-cutover).

## Fault matrix

- [x] Inject interruption before and after each checkpoint, validation and pointer commit. Exercise low disk, stale source, bad digest, conflicting writer, failed extraction, missing query model and process restart.
- [x] Hold a slow search open across cutover while issuing new vector and hybrid searches. Every read must return exclusively A or B with its matching generator. Repeat across widths and with encrypted SQLite. Check rollback and cleanup with a retained reader.

These checks cover host registry transactions, source checkpoints, process
restart and disk headroom refusal. Physical storage exhaustion and mobile
filesystem locking remain unverified. See the fault results in STATUS.md.

## Verification

```powershell
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Onnx.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project embeddings/tests/Qavren.Edge.VectorData.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project foundation/tests/Qavren.Edge.Sqlite.Cipher.Tests -c Release -p:TargetFrameworks=net10.0
```

Run phase A tests before implementing B. For B, record the active ID and expected hit IDs from the test harness at each fault boundary. No query should observe a partial generation.

[Roadmap and shared checks](README.md)
