# 11 · Multiple conversation caches under a memory budget

**P3 · Deferred unless the experiment succeeds.** Determine whether reusing a generator when a user returns to a conversation saves meaningful prefill time on target devices. Preserve the current one-entry default and one active turn per model.

## 1. Measure the existing cache first

- [x] On Windows x64 use [CacheStudy](../../../../benchmarks/Qavren.Edge.Benchmarks/Chat/CacheStudy.cs) beside `ChatBenchmarks` to compare disabled caching, the existing single entry and an experimental two-entry configuration. Use deterministic A–A, A–B–A, A–B–C–A and edited-history sequences at several context lengths. Measure prompt tokens actually prefetched, time to first token, decoding time, hits, rebuilds, native process memory and retained leases.
- [x] Repeat on the host with changing synthetic retrieved context in the same message positions as the default RAG pipeline. Check the rendered prefix and report only counts, measurements and comparisons. Both presets rebuilt on every change.
- [ ] Exercise both shipped model shapes on target devices that meet their individual budgets. Record memory pressure, device tier and thermal conditions. No prompts or conversation IDs in diagnostic output.
- [x] On the host start with [ChatMemoryBudget](../../../../chat/src/Qavren.Edge.Chat.Onnx/ChatMemoryBudget.cs). Estimate retained cost from allocated context capacity, KV geometry and measured generator overhead. At 112 KiB per token, one 4,096-token KV allocation is 448 MiB before other allocations. Validate estimates against actual resident memory. Count shared weights once and account for every retained generator and the active turn.
- [x] Set target latency savings, permissible peak memory and eviction recovery time before the trial.
- [x] Record the decision and results. Keep the current implementation if any gate fails.

### Study criteria recorded before measurement

Use the existing single entry as the control. Require at least 20% and
100 ms lower median time to first token on returning after one intervening
conversation, with no more than 10% regression on other sequences.
Require matching greedy output and prefix tokenization, no context leaks,
one active turn, zero leases after cleanup and no pressure events. Cap
process peak working set at 2 GiB and incremental peak at 192 MiB over
the control. Require eviction to release leases within 250 ms and working
set within 64 MiB of the single-entry post-eviction reading after two
seconds. These are screening targets for the experiment. A device must
also preserve the existing budget reserve. Missing device evidence or an
unbounded native allocation blocks promotion.

### Decision · 2026-12-27

**Keep one entry.** [Windows host results and reproduction](../../../site/benchmarks.md#conversation-cache-study)
cover both presets at 1,024 and 4,096 tokens. A second slot saved
85–95% of time to first token on A–B–A. Greedy text differed from two
matching fresh turns on 27 of 36 hits, including 9 of 12 single-entry
hits. At 4,096 both two-slot peaks exceeded 2 GiB and added more than
192 MiB. The largest regression after eviction was 12.7%.

The host stores only one drop callback. Two strictly sequential clients
on the same loaded model suffice for this experiment. Explicit disposal
released all leases. Pressure eviction, isolation and device behavior
remain unverified. Investigate the existing parity failure and calibrate
KV memory on real hardware before reconsidering the feature.

### Single-entry follow-up · 2026-12-28

- [x] Compare the stored layer-zero keys at the final answer token with
  fresh input and a one-token replay control. The [native comparison](../../../site/benchmarks.md#check-native-token-replay)
  failed for all four preset/context pairs despite matching prompt IDs.
  The control restored the row in all eight heads and matched fresh
  output in each case. No change to client behavior or capacity.
- [x] Separate missing keys from differences caused by batching on the
  Windows host. [Repeated turns](../../../site/benchmarks.md#repeated-turns--windows-x64-2026-12-29)
  reproduced a Qwen3 output difference with a fresh generator given
  the same batches. A populated key row alone cannot establish parity.

### Approved single-entry correction · 2026-12-29

- [x] Reproduce the missing key at one- and six-token caps with the
  [committed fixture](../../../../chat/tests/Qavren.Edge.Chat.Tests/Tier2/ConversationCacheTests.cs).
  Verify exact IDs and populated boundary keys over successive hits.
- [x] Replay only a pending token with a nonempty suffix. Keep delta
  accounting and rebuild when the generator cannot rewind. Check a
  template-restored stop marker, cancellation during prefill, rebuild
  and lease release.
- [x] Reproduce and fix the duplicate terminal token when CPU search
  ends without extending the sequence. Verify both presets in a
  Windows x64 Native AOT consumer.
- [x] [Compare both presets](../../../site/benchmarks.md#single-entry-fix)
  at 1,024 and 4,096 tokens on Windows x64. All four matched fresh
  generation with identical batches. Llama at 1,024 differed from
  single-batch generation. Sections 2 and 3 remain deferred.

## 2. Prototype only after the measurement decision

Deferred along with section 3. The existing cache failed the greedy output check on the host.

- [ ] Extend `EdgeChatOptions` with opt-in limits on count and retained bytes. Preserve disabled behavior and a capacity of one by default. Apply the lower of application limits and available model headroom. If headroom is unknown, retain at most the existing behavior. Evict idle entries before allocating another generator.
- [ ] In [ConversationCache](../../../../chat/src/Qavren.Edge.Chat.Onnx/Internal/ConversationCache.cs) track entries by conversation within the owning model client. Use least-recently-used eviction under the existing synchronization discipline. Transfer exclusive ownership to a turn when checked out. Never dispose an active native generator in a pressure callback.
- [ ] In `EdgeChatClient` preserve the current null-ID miss, exact ID match, rendered-prefix comparison, model/session identity, guidance exclusions, context capacity and stop-state checks. Discard incompatible entries. A changed system prompt, history, tokenizer, model or access scope invalidates reuse. Keep the model gate and queue behavior unchanged.
- [ ] Review every call to `Take`, `PeekLease`, `Release`, `Drop` and host cache callbacks. A pressure event during a turn must prevent that entry being reinserted. Detach idle entries under the lock, dispose generators before leases outside the lock and release each resource exactly once even if cleanup reports an error.
- [ ] On lifecycle events already requiring a drop, model unload, client disposal or account change, clear all relevant entries. Preserve existing cancellation and termination registration ordering. Provide a way for the app to invalidate a conversation when access changes. Report counts, estimated bytes and eviction reasons through existing diagnostics.

## 3. Test ownership and isolation

- [ ] Extend `ConversationCacheUnitTests`, `StreamingContractTests`, `ChatMemoryBudgetTests`, `QueueingTests` and `LifecycleTests` using fake generators with disposal counters. On branches containing `ConversationReuseRuleTests` extend that suite. Cover disabled mode, limits of one and two, an individually oversized entry, a null ID and a cache miss from altered history.
- [ ] With two compatible entries, A–B–A must append only A's suffix. Compare tokens and output against a fresh deterministic A run. Exercise same IDs across clients and changed scopes. Verify no B context reaches A. With capacity one the final A rebuilds. Under a byte cap evict before a new allocation exceeds the limit.
- [ ] Inject pressure while checking out, generating and returning an entry. Cancel a queued and an active turn, fail generator construction and unload with idle leases outstanding. Assert exact disposal counts, zero leaked leases and unchanged single-turn serialization.
- [ ] Repeat the original physical-device trial with the final implementation. Include memory after eviction, repeat cycles and a long session. Document supported budgets and the outcome in `chat/README.md` and [benchmarks](../../../../docs/site/benchmarks.md).

## Verification

```powershell
dotnet run --project chat/tests/Qavren.Edge.Chat.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

For the real model, stage the verified chat bundle, set `QAVREN_EDGE_CHAT_MODEL_DIR` and run `dotnet run --project benchmarks/Qavren.Edge.Benchmarks -c Release -p:TargetFrameworks=net10.0 -- --filter '*Chat*'`. Verify the selected cases ran. Retain the single-entry default even on a successful trial.

[Roadmap and shared checks](README.md)
