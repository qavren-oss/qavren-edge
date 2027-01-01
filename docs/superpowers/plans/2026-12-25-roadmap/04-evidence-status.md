# 04 · Evidence status for RAG answers

**P1 · Following release.** Let a caller determine what happened to the evidence for an individual answer. Keep the existing `GroundedPropertyKey` value and citation annotations backward compatible.

## 1. Freeze the current contract

- [x] Extend `chat/tests/Qavren.Edge.Rag.Tests/RagChatClientStreamingTests.cs` and `RagChatClientNonStreamingTests.cs` for retrieval skipped by policy, a swallowed error, no hits, hits outside budget, context with no markers, disabled citations, duplicate markers and a mixed answer such as `A [1], B [9]`.
- [x] Capture [current final-update behavior](../../../../chat/src/Qavren.Edge.Rag/RagChatClient.cs), including `AttachSourcesToResponse=false`, `ShortCircuitOnNoContext`, custom formatters, `ExtractiveChatClient` and cancellation during enumeration. Preserve the text, annotation spans, source ordinals and number of updates for legacy callers.

## 2. Add one per-response evidence value

- [x] Add a documented immutable `RagEvidence` value and a property key beside `RagCitations.GroundedPropertyKey`. Provide a typed reader for completed responses and final updates. Make publication opt-in initially so source suppression and the existing pass-through path keep their behavior.
- [x] Record retrieval outcome, retrieved and included counts, whether context was attached, citation-resolution state, resolved and unresolved marker counts and verification status. Do not include source text, query text, exception messages or identifiers. Missing evidence means unknown. A skipped verifier reports `NotRun`.
- [x] Build this value from the turn's local retrieval and annotation results. Avoid reading shared `RagStatistics.Last*` fields. Account for formatting that yields an empty block. Preserve legacy `Grounded` semantics even when the new fields are more precise.
- [x] In `RagCitations.Build` count marker occurrences independently of deduplicated annotations. Count only ordinals present in the final included list. Preserve existing handling of invalid and oversized markers. Distinguish disabled parsing from a parsed answer with no markers.

| Scenario | Retrieval | Attached | Resolved / unresolved | Verification |
|---|---|---|---|---|
| Policy skipped | Skipped | No | Unprocessed | NotRun |
| Retriever threw and continuation is allowed | Failed | No | Unprocessed | NotRun |
| No hits | Empty | No | Unprocessed | NotRun |
| Hits all excluded by budget | Succeeded | No | Unprocessed | NotRun |
| One included source, no markers | Succeeded | Yes | 0 / 0 | NotRun |
| One included source, `[1] [1] [9]` | Succeeded | Yes | 2 / 1 | NotRun |
| Contradiction with a valid `[1]` | Succeeded | Yes | 1 / 0 | NotRun |

## 3. Publish once and preserve streaming

- [x] Finalize evidence after the full answer is available. Cover the no-context short circuit, pass-through, empty model response and extractive paths. When evidence is enabled and no final update exists, define a single metadata-only terminal update. Never label a cancelled or failed stream completed.
- [x] In aggregation, preserve the same evidence and move annotations to the accumulated text as today. Test markers split across updates, non-BMP characters, two simultaneous turns and an inner client returning conflicting properties. The outer RAG stage owns the final evidence.
- [x] Update `AskPage.xaml.cs`, the RAG package README and chat guide to show “Context attached” and “Citations resolved”. Keep sources hidden when publication is disabled. Explicitly document that a valid citation can accompany a false claim.

## 4. Optional verification decision

- [x] Use [05](05-retrieval-evaluation.md) to compare a concrete verifier against labeled supported, contradicted, partially supported and insufficient-evidence examples. Measure latency, native memory and false positives. See the [measurement](04-verifier-measurement.md). Approve a separate public interface only after the evaluator demonstrates value.
- [ ] If approved, pass the completed answer and only the evidence actually shown to the model. Require explicit opt-in for any external processing. Define supported, contradicted, inconclusive and failed outcomes. A timeout or absent verifier can never produce a positive verdict. Keep cancellation distinct. A streaming verdict arrives at the end and cannot retract text already displayed.

## Verification

```powershell
dotnet run --project chat/tests/Qavren.Edge.Rag.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project chat/tests/Qavren.Edge.Chat.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

Run `RagCitationsBuildTests`, `SourceChannelTests` and the streaming, non-streaming, extractive and privacy suites. Assert the table for both answer modes, including a contradictory answer with a valid marker and no verifier.

[Roadmap and shared checks](README.md)
