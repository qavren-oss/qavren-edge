# Qavren.Edge.Rag

The retrieval-augmented generation recipe of the Qavren.Edge suite, over any
`Microsoft.Extensions.AI` chat client and any `Microsoft.Extensions.VectorData` store:
`IEdgeRetriever`, `VectorStoreRetriever` (keyed collections, hybrid search opt-in), the
`UseRag()` pipeline step that puts numbered context under a token budget, `[n]` citations
returned as `CitationAnnotation` with text-span regions, and `ExtractiveChatClient` as the
no-LLM floor. No ONNX dependency; pairs with `Qavren.Edge.Chat.Onnx` or any other client.

```
dotnet add package Qavren.Edge.Rag
```

```csharp
builder.UseQavrenEdge(edge => edge
    .UseSqliteNative()
    .AddSqlite(o => o.DatabaseName = "notes.db")
    .AddOnnxEmbeddings(o => o.Preset = EmbeddingPresets.MiniLmL6V2Int8)
    .AddVectorStore()
    .AddVectorCollectionMigration<string, Note>(version: 1, "notes")
    .AddEdgeRag(o => o.AttachEvidenceToResponse = true)
    .AddOnnxChat(ChatPresets.Llama32_1BInstructInt4, pipeline: chat => chat.UseRag())
    .AddVectorStoreRetriever<string, Note>("notes",
        n => new RagSource(n.Key, n.Body) { Title = n.Title, Uri = n.Url }));

var response = await chat.GetResponseAsync("what does the warranty cover?");
foreach (var citation in response.Messages[^1].Contents
                                 .SelectMany(c => c.Annotations ?? [])
                                 .OfType<CitationAnnotation>())
    Console.WriteLine($"[{citation.Title}] {citation.Url}");
```

When streaming, citations arrive once on the final metadata update and their spans index the
accumulated answer.

## Read per-answer evidence

Enable `AttachEvidenceToResponse` as shown above. Use `response.GetEvidence()`
or `update.GetEvidence()` on the final streaming update. A missing value means
unknown. A successful stream with no updates gets one metadata-only update.

```csharp
if (response.GetEvidence() is { } evidence)
{
    Console.WriteLine($"Context attached {evidence.ContextAttached}");
    Console.WriteLine($"Citations resolved {evidence.ResolvedMarkers}, unresolved {evidence.UnresolvedMarkers}");
    Console.WriteLine($"Marker status {evidence.CitationStatus}");
}
```

`RetrievedCount` counts hits before formatting. `IncludedCount` counts retained
sources. A custom formatter can return an empty string even when sources remain
available to the extractive client. In that case `ContextAttached` is false
and the legacy grounded flag stays true. With evidence enabled, a budget that
fits zero sources follows `ShortCircuitOnNoContext`. The default legacy behavior
is error 7204.

Repeated markers count separately. A valid citation can accompany a false claim.
`Verification` is always `NotRun`. To hide source details while publishing counts,
set `AttachSourcesToResponse = false` with evidence enabled. Citation spans
remain available without titles, links, identifiers or snippets. Answer text
can still quote the sources. `EmitCitations = false` disables marker parsing.

## Limit a turn to selected documents

Use `new ChatOptions().SetRetrievalScope(new RetrievalScope(sourceIds: ["manuals"]))`.
`RagOptions.RequireScope` rejects missing scopes even on passthrough turns.
An empty list selects nothing. An absent scope keeps normal retrieval unless required.
Use well-formed Unicode source and document IDs. An unpaired surrogate
rejects the scope before retrieval. A literal U+FFFD remains a distinct, valid character.
The application must authorize the selection and separate histories across users.

For typed records set `VectorStoreRetrieverOptions<TRecord>.ScopeFilter` to map
all supplied restrictions to a translatable predicate. Reject any field your
store cannot enforce. The existing `Filter` is always combined with that predicate
using AND. A custom retriever must opt in via `SupportsScope` and enforce
`RetrievalRequest.Scope`. Scoped failures stop the turn even when
`ContinueOnRetrievalFailure` is enabled. For ingestion, the optional
`Qavren.Edge.Ingestion.Rag` package supplies this mapping.

`AddCompositeRetriever` reads several retrievers in order, for example a user's records and a
bundled glossary, each with its own result cap, ID prefix and score weight. It forwards a scope to
every lane and refuses a scoped request when any lane cannot enforce one.

Sub-project README: [chat/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/chat/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge
