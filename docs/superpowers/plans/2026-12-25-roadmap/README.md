# Qavren.Edge implementation roadmap

December 25, 2026 · Proposed work · Baseline `907698c`

The first release should let an app start offline and keep searches coherent when the embedding model changes. The next release makes retrieval easier to scope and evaluate. Later work depends on those guarantees and on measurements from real devices.

Each numbered plan is independently reviewable. Numbers identify documents, including plans with more than one delivery phase. The proposal column maps back to the original review. Checkboxes describe work still to do. API names and package boundaries proposed below are design choices for review.

## Delivery order

| When | Plan | Proposal | First deliverable and dependencies |
|---|---|---|---|
| Next release | [01 · Embedding consent](01-embedding-consent.md) | 2 | Cold startup without a download. Explicit provisioning works without restarting. |
| Next release | [02A · Index migration safety](02-index-migrations.md) | 3 | Reject incompatible reads and repair failed checkpoints before enabling live migration. |
| Next release | [12 · Documentation and release checks](12-docs-release.md) | Release | Reconcile upstream fixes first. Update behavior examples alongside 01 and 02A. |
| Following release | [03 · Scoped retrieval](03-scoped-retrieval.md) | 1 | Filter existing fields first. Use 02A's compatibility checks for the ingestion adapter. |
| Following release | [04 · Evidence status](04-evidence-status.md) | 5 | Publish per-answer facts. Semantic verification was measured and is not built ([record](04-verifier-measurement.md)). |
| Following release | [05 · Retrieval evaluation](05-retrieval-evaluation.md) | New | Establish the current baseline early. Add scope and evidence cases as 03 and 04 land. |
| Following release | [06 · Hybrid explanations](06-hybrid-explanations.md) | 8 | Compare both search paths with 05. Preserve ordinary result ordering. |
| Later | [07 · Structured chunking](07-structured-chunking.md) | 6 | Extend the recipe from 02A. Compare quality with 05. |
| Later | [08 · Backup and maintenance](08-backup-maintenance.md) | 4 | Ship verified backup separately. Evaluate vector compaction after 02B. |
| Later | [02B · Atomic generation cutover](02-index-migrations.md) | 3 | Requires 01, 02A and generation-aware retrieval in 03. |
| Conditional | [09 · Smaller embedding widths](09-embedding-widths.md) | 10 | Require reference outputs, 05 quality results and 02B for migrations. |
| Conditional | [10 · OS-managed transfers](10-background-transfers.md) | 9 | Start after 01. Ship each platform only after device tests. |
| Conditional | [11 · Conversation cache](11-conversation-cache.md) | 7 | Measure first. Keep one cache unless the measured gain justifies native memory. |
| Measured | [13 · RAG prompt wording](13-rag-prompt-wording.md) | New | Another wording was measured and failed its rule. The default stays. |

## How to use the plans

- [x] Compare the target branch with this baseline before editing. Upstream includes [startup ordering](https://github.com/qavren-oss/qavren-edge/pull/94), [host and chat refactoring](https://github.com/qavren-oss/qavren-edge/pull/95) and [documentation fixes](https://github.com/qavren-oss/qavren-edge/pull/114). Preserve those changes where present. Check actual package pins on the target branch.
- [ ] Take one independently testable phase per change. Start with its failing test or baseline measurement. Run the listed commands from the repository root using the SDK in [global.json](../../../../global.json). Follow [CI](../../../../.github/workflows/ci.yml) for native assets, workloads, trim checks and device builds. A skipped hardware or model test provides no evidence for a release decision.
- [ ] For public changes, compile an existing consumer unchanged and a small consumer using the new API. Preserve package boundaries, parameter names, existing positional constructors and third-party interface implementations. Update XML docs, package README and sample together. Call out behavior changes in [12](12-docs-release.md).
- [ ] For storage changes, open a copy of the previous release's database. Exercise fresh creation, interrupted upgrade, successful upgrade and rollback or a clear refusal to downgrade. Keep the two migration versions already claimed by `AddIngestion`. Reserve any additional version explicitly with the application.
- [ ] For failures, use existing typed errors where their meaning fits. Allocate new codes through [the error catalog](../../../../foundation/docs/errors.md) and test their ranges. Keep document text, prompts, private identifiers, file paths, tokens and keys out of new diagnostics.
- [ ] Record the commit, host or device, runtime, model revision and observed results with each change. Distinguish host results from physical-device results. Ship a conditional feature only after recording the decision and supporting evidence.

## Scope

Multilingual tokenization, scanned-PDF OCR and chat tool calling retain their existing deferrals. Revisit them separately. Existing chunk diffing, vector reuse, transfer retries and citation parsing remain the starting points for the work here.
