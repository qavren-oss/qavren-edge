# 01 · Explicit embedding provisioning and offline startup

**P0 · Next release.** An app using the full quick start can open its database offline on a clean install. Only an explicit transfer request may use the network. After approval, the same host can ingest and search.

## 1. Reproduce all entry points

Implementation evidence is in [STATUS.md](STATUS.md). The SQLite tests live in `Ingestion.Tests/Runtime/OfflineStartupTests.cs` because that project already stages the native provider.

- [x] In `ingestion/tests/Qavren.Edge.Ingestion.Onnx.Tests` extend `RegistrationTests.cs` with the normal four-call builder chain, an empty model root, a tiny pinned model and a counting HTTP handler. Start the real host and query a SQLite table. Capture requests made before the first embedding call.
- [x] Trace [startup](../../../../ingestion/src/Qavren.Edge.Ingestion.Onnx/Internal/OnnxIngestionStartupTask.cs) through `OnnxIngestionBinding.ResolveAsync` and [tokenizer creation](../../../../embeddings/src/Qavren.Edge.Embeddings.Onnx/Internal/EdgeTokenizerProvider.cs). The provider ensures the whole manifest. Cover direct generation, session acquisition, ingestion, vector queries, diagnostics, startup warm-up and two named presets separately.
- [x] Reuse `HttpModelSourceTests` for denial, digest failures, resume and progress. Add an end-to-end denial case that leaves the registered HTTP source enabled. This catches an accidental call to `EnsureAsync` even when the global download switch permits it.

## 2. Separate local resolution from transfer

- [x] In `embeddings/src/Qavren.Edge.Onnx` factor the local file, verified cache and bundled asset paths out of `Internal/OnnxModelStore.cs`. Preserve its per-model gate, source ordering, hash checks and marker publication. Local lookup may verify files and import bundled bytes. A plan must perform neither operation.
- [x] Give built-in embedding callers a local-only resolution path. Treat unclassified custom sources as potentially remote. Provide a documented opt-in for trusted local sources and keep existing `IOnnxModelSource` and `IOnnxModelStore` implementations source compatible. A missing local capability must never fall back to unrestricted transfer.
- [x] Route the tokenizer and embedding session paths through local resolution. Check `OnnxEmbeddingsEdgeBuilderExtensions.cs` and `Internal/OnnxSessionHost.cs`, including keyed registrations and shared models. Keep explicit chat provisioning functional. Do not toggle singleton `AllowDownload` around a request.
- [x] Add a named embedding provisioner in `Qavren.Edge.Embeddings.Onnx` following [the chat contract](../../../../chat/src/Qavren.Edge.Chat.Onnx/IChatModelProvisioner.cs). Derive a read-only plan from the manifest and local state. Include identity, SPDX license, total bytes, remaining estimate, free space if known, safety margin and readiness. Distinguish cached, partial and unverified files. No HTTP, directory creation, marker writes or session loads during planning.
- [x] Let the application show the plan and call `ProvisionAsync` for that identity. Recheck identity, policy and available space after acquiring the gate. Reject a stale plan if the revision changed. Honor the HTTP disable switch even on approval. Reuse `ModelProvisioningProgress` and the existing digest and resume logic. A denial, cancellation or hash failure leaves no new ready marker. Coalesce concurrent approvals for the same manifest.

## 3. Keep startup usable

- [x] Split `IngestionValidateStartupTask` into configuration checks and tokenizer-dependent preparation. Validate generator registration, preset projection, collection shape and extractor configuration at startup. Defer prefix token counting, chunk budget resolution and final recipe construction only when the model is unavailable.
- [x] Replace the synchronous resolution fallback in `OnnxIngestionBinding` on this path. Await host startup and prepare once per registration before `IngestionPipeline` builds a runner. Concurrent calls share a successful result. A denied or cancelled attempt can retry after provisioning. Keep malformed configuration errors visible.
- [x] Exercise status, deletion and diagnostics while a model is missing. Keep model-independent operations available and report pending recipe validation accurately. A model-dependent operation must fail before writing ingestion state. Explicit require-at-startup and warm-up options must document their local-only failure behavior.
- [x] In the MAUI sample, show the plan and progress on `EmbeddingsPage.xaml.cs`. Link the missing-model state from ingestion and search.
- [x] Update the root quick start, ONNX README, embedding package READMEs and error remediation for explicit provisioning.
- [x] Update the site and [upgrade instructions](../../../site/getting-started.md#upgrading-from-first-use-downloads) for apps that relied on first-use downloads. Carry the release-wide guide into [Plan 12](12-docs-release.md).

## Release checks

Host evidence uses a tiny pinned fixture and an in-process HTTP handler. Physical device checks remain open.

- [x] Host — Fresh install, decline, restart and try all entry points. Expect zero HTTP requests and successful normal host startup. Repeat with bundled and preverified files while offline.
- [x] Host — Approve only model A. Exercise A and B concurrently. Check A works immediately, B remains unavailable and a failed transfer can resume after a restart. Repeat with an over-budget plan, an unknown free-space reading and a changed digest.
- [x] Host — Run chat provisioning regression tests with both packages installed. A chat approval cannot authorize an embedding download.
- [x] Supplemental Windows x64 Release UI check. Verified decline, a refused transfer, recovery, model reuse with HTTP blocked, separate chat consent and cancellation between files with retry after restart. See [Windows sample follow-up](STATUS.md).
- [x] Supplemental Android API 33 x86_64 emulator check. Verified offline startup, decline, failed offline approval, online approval and offline model reuse after force-stop. Chat still required consent. All seven `OfflineStartupTests` passed in the Android Release runner. See [Android follow-up](STATUS.md#workspace-and-android-follow-up--2026-12-28).
- [ ] Verify the above outcomes in the sample on physical Android hardware, including interrupted transfer. Partly covered by the [Pixel walkthrough](STATUS.md#plan-12-pixel-sample-walkthrough--2026-12-30): decline, approval and offline model reuse after a cold restart. Still open in the sample: a failed offline approval, separate chat consent and an interrupted transfer.
- [x] Supplemental iOS 27.3 arm64 simulator check. A fresh install offered MiniLM, decline left no model files, and a restart offered approval again. Approval produced the pinned graph and 384 dimensions. A restart reused the existing model and left chat unprovisioned. Debug and trimmed Release each recorded one sleep/resume pair per background round trip. All seven `OfflineStartupTests` passed in the iOS Release runner. The [LLVM-enabled rerun](STATUS.md#ios-llvm-follow-up--2026-12-28) also passed, including model reuse and two lifecycle round trips in the sample. Networking stayed enabled for the sample. See [Apple checks](STATUS.md).
- [x] Supplemental Mac Catalyst ARM64 Release check. Verified decline without model files, raw note search, approval, 384 dimensions, model reuse after restart and independent chat consent with networking enabled. See [Mac Catalyst follow-up](STATUS.md).
- [ ] Verify all the above outcomes on physical iOS hardware, including offline use and interrupted transfer.

## Verification

```powershell
dotnet run --project embeddings/tests/Qavren.Edge.Onnx.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project embeddings/tests/Qavren.Edge.Embeddings.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Onnx.Tests -c Release -p:TargetFrameworks=net10.0
dotnet run --project ingestion/tests/Qavren.Edge.Ingestion.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project chat/tests/Qavren.Edge.Chat.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

Expect the registration, model store, session, generator and ingestion suites to pass without live HTTP. Inspect the counting handler and files in the temporary root, including after cancellation.

[Roadmap and shared checks](README.md)
