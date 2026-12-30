# Qavren.Edge.Chat.Onnx

An on-device `Microsoft.Extensions.AI` `IChatClient` over ONNX Runtime GenAI (sub-project 4).
Presets with pinned SHA-256 digests (`ChatPresets.Llama32_1BInstructInt4`,
`ChatPresets.Qwen3_600MInt4`), consent-gated provisioning, a KV-cache-aware context budget
with a ladder for small phones, thermally paced streaming, cooperative termination under memory
pressure, a conversation cache, and history reduction with pinning. Error codes 7000-7299.

```
dotnet add package Qavren.Edge.Chat.Onnx
```

```csharp
builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "notes.db")
    .AddOnnxChat(ChatPresets.Llama32_1BInstructInt4)
    .AddHuggingFaceModelSource());

var models = sp.GetRequiredService<IChatModelProvisioner>();
var plan = models.Plan();
if (!plan.Provisioned)
{
    // The app shows the size and license, then asks for approval.
    if (!plan.FitsOnDisk || !await ConfirmChatDownloadAsync(plan)) return;
    await models.ProvisionAsync(cancellationToken: cancellationToken);
}

var chat = sp.GetRequiredService<IChatClient>();
await foreach (var update in chat.GetStreamingResponseAsync("summarise my week"))
    Console.Write(update.Text);
```

`ConfirmChatDownloadAsync` represents the app's confirmation UI. Downloads
run in the app process. After interruption, ask for approval again using a
fresh plan. Resuming a partial file depends on HTTP range support. A server
returning the entire file can exceed the estimate in `BytesToTransfer`.

There is no default preset and nothing downloads implicitly. Use the registered client
to serialise turns on a model. A fifth waiting turn gets `ChatBusy` by default.

The client caches one conversation. When GenAI has selected an answer
token but has yet to evaluate it, the next prompt includes that token
once to [complete the cache](https://edge.qavrensolutions.com/benchmarks.html#check-native-token-replay).
A failed rewind triggers a full rebuild. [Batching can change greedy output](https://edge.qavrensolutions.com/benchmarks.html#single-entry-fix).
To prefill the full prompt every turn, pass `options => options.EnableConversationCache = false`
as the second argument to `AddOnnxChat`.

On iOS, a multi-GB model needs two entitlements in the consuming app:
`com.apple.developer.kernel.increased-memory-limit` and
`com.apple.developer.kernel.extended-virtual-addressing`. No Windows TFM: GenAI ships no Windows
platform asset (the `net10.0` build covers desktop).

Sub-project README: [chat/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/chat/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge
