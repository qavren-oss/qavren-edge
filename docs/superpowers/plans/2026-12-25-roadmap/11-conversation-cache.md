# 11 · Multiple conversation caches under a memory budget

**P3 · Deferred unless the experiment succeeds.** Determine whether reusing a generator when a user returns to a conversation saves meaningful prefill time on target devices. Preserve the current one-entry default and one active turn per model.

## 1. Measure the existing cache first

- [ ] In `benchmarks/Qavren.Edge.Benchmarks/Chat/ChatBenchmarks.cs` compare disabled caching, the existing single entry and an experimental two-entry configuration. Use deterministic A–A, A–B–A, A–B–C–A and edited-history sequences at several context lengths. Measure prompt tokens actually prefetched, time to first token, decoding time, hits, rebuilds, native process memory and retained leases.
- [ ] Repeat with retrieved context that changes between turns. Verify that rendered prompts remain prefix-compatible before interpreting a hit rate. Exercise both shipped model shapes on devices that meet their individual budgets. Record memory pressure, device tier and thermal conditions. No prompts or conversation IDs in diagnostic output.
- [ ] Start with [ChatMemoryBudget](../../../../chat/src/Qavren.Edge.Chat.Onnx/ChatMemoryBudget.cs). Estimate retained cost from allocated context capacity, KV geometry and measured generator overhead. At 112 KiB per token, one 4,096-token KV allocation is 448 MiB before other allocations. Validate estimates against actual resident memory. Count shared weights once and account for every retained generator and the active turn.
- [ ] Set target latency savings, permissible peak memory and eviction recovery time before the trial. If the measured benefit is small, native allocation cannot be bounded or device pressure increases unacceptably, publish the results and keep the current implementation. No multi-entry option is needed in that outcome.

## 2. Prototype only after the measurement decision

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
