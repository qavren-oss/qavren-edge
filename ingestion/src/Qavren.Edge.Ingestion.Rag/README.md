# Qavren.Edge.Ingestion.Rag

Search an existing ingestion collection from `UseRag()`. This optional adapter
uses the registered schema, store and query generator. It works with model
clients and `ExtractiveChatClient`. With `AddIndexMigrations`, each request
holds one active generation and its matching query generator through vector
or hybrid retrieval. Existing scopes and host filters apply across cutover.

```sh
dotnet add package Qavren.Edge.Ingestion.Rag
```

```csharp
using Microsoft.Extensions.AI;
using Qavren.Edge.Ingestion;
using Qavren.Edge.Ingestion.Rag;
using Qavren.Edge.Rag;

// After configuring SQLite, the vector store, ingestion and the chat pipeline
edge.AddEdgeRag(o => o.RequireScope = true)
    .AddIngestionRetriever("chunks", o =>
    {
        o.Filter = row => (string)row[IngestionColumns.SourceId]! == "manuals";
        o.Title = chunk => chunk.Breadcrumb;
    });

var options = new ChatOptions().SetRetrievalScope(new RetrievalScope(
    documents: [new ScopedDocument("manuals", "warranty.md")]));
var response = await chat.GetResponseAsync("What is covered?", options, cancellationToken);
```

Use IDs from the ingestion source. Each list accepts up to 128 entries, each
ID up to 4096 characters. IDs compare ordinally. The source list, document pairs
and host filter intersect before ranking. An empty list or empty scope yields
no sources. Omitting a scope leaves the host filter in effect unless `RequireScope`
rejects the turn. Scoped failures stop the turn without a broader search.

Authorize IDs in the application. Keep history separate across users and access
domains. The model receives selected text and public display metadata. Supply
only public titles and credential-free HTTPS links through `Title` and `Uri`.
The application receives the stable chunk key, source-qualified `Document`,
`Breadcrumb`, nullable `Page` and half-open `CharStart` and `CharEnd` offsets
in extracted UTF-16 text. Repeated CSV header context is excluded from
the source range. Citation marker positions still index the answer. No raw row or diagnostic path is attached.

Fields declared through `IngestionOptions.MetadataFields` are columns too. Filter
on one by name and read display values from `IngestedChunk.Metadata`:

```csharp
o.Filter = row => (string)row["tenant"]! == "acme";
o.Title = chunk => chunk.Metadata.GetValueOrDefault("title") as string;
```

A chunk without a value for the filtered field does not match. The filter is
host policy fixed at registration. See
[Selected metadata](https://github.com/qavren-oss/qavren-edge/blob/main/ingestion/README.md#selected-metadata).

Search uses hybrid relevance when full text is indexed and keywords are available.
Otherwise it returns vector distance. Higher relevance and lower distance rank first.
