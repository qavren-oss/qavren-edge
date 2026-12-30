using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qavren.Edge.Ingestion.Extractors.Tests;
using Qavren.Edge.Ingestion.OpenXml;
using Qavren.Edge.Rag;
using Qavren.Edge.Rag.Tests.Fakes;
using Qavren.Edge.Sqlite;
using Qavren.Edge.Sqlite.Native;
using Qavren.Edge.VectorData;
using Xunit;

namespace Qavren.Edge.Ingestion.Rag.Tests;

public sealed class ScopedRetrievalTests : IAsyncLifetime
{
    private static readonly string[] PrivateValues = ["scope-", "Alpha", "Beta", "Secret", "private/path"];
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly Generator _generator = new();
    private readonly ServiceProvider _provider;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private IEdgeRetriever Retriever => _provider.GetRequiredService<IEdgeRetriever>();

    public ScopedRetrievalTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEmbeddingGenerator>(_generator);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_generator);
        services.AddQavrenEdge(edge => edge.UseSqliteNative()
            .AddSqlite(o =>
            {
                o.Directory = _directory.FullName;
                o.DatabaseName = "scope.db";
                o.Pooling = false;
            })
            .AddVectorStore(o => o.Rrf.CandidateMultiplier = 1)
            .AddDocxExtractor()
            .AddCsvExtractor(hasHeader: true)
            .AddIngestion(1, o =>
            {
                o.Model = new("test", 4, 256, "Mean") { EmbeddingRevision = "v1" };
                o.Chunking.MergeShortSections = false;
            })
            .AddIndexMigrations(3)
            .UseChunkTokenizer(_ =>
            {
                using var vocab = new MemoryStream("[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\n"u8.ToArray());
                return EdgeTokenCounter.CreateWordPiece(vocab, 256);
            })
            .AddIngestionRetriever("chunks", o =>
            {
                o.Filter = row => (string)row[IngestionColumns.DocumentId]! != "blocked";
                o.Title = chunk => chunk.Text.Contains("Alpha", StringComparison.Ordinal) ? "Guide" : "Handbook";
                o.Uri = chunk => new Uri(chunk.SourceId == "scope-a" ? "https://example.org/guide" : "file:///private");
            }));
        services.AddKeyedSingleton("replacement", (sp, _) => new IndexProfile(
            new ChunkModelProfile("test", 4, 256, "Mean") { EmbeddingRevision = "v2" },
            sp.GetRequiredService<IChunkTokenizer>(), new Generator(), _ => ValueTask.FromResult(true)));
        _provider = services.BuildServiceProvider();
    }

    public async ValueTask InitializeAsync()
    {
        await Seed("scope-a", Item("same", "Alpha warranty details."), Item("other", "Extra warranty information."),
            Item("blocked", "Secret warranty warranty warranty.")).ConfigureAwait(true);
        await Seed("scope-b", Item("same", "Beta warranty warranty warranty."), Item("other", "Beta warranty warranty.")).ConfigureAwait(true);
        async Task Seed(string source, params DocumentSourceItem[] items)
        {
            var result = await _provider.GetRequiredService<IIngestionPipeline>()
                .RunAsync(IngestionSource.Items(items, source), cancellationToken: Token).ConfigureAwait(true);
            Assert.Equal(IngestionRunOutcome.Completed, result.Outcome);
        }

        static DocumentSourceItem Item(string id, string text) =>
            new(id, IngestionMediaTypes.PlainText,
                _ => ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text))), "/private/path");
    }

    [Fact]
    public async Task Docx_passage_has_source_offsets_and_independent_answer_marker_offsets()
    {
        var item = DeterministicOpc.Item("headings");
        var result = await _provider.GetRequiredService<IIngestionPipeline>()
            .RunAsync(IngestionSource.Items([item], "word"), cancellationToken: Token);
        Assert.Equal(3, result.ChunksAdded);
        var hits = await Retriever.RetrieveAsync("body", new() { Scope = new(["word"]) }, Token);
        var hit = Assert.Single(hits, h => h.Text == "Body under the h2.");
        Assert.Equal("Top level heading › Second level heading", hit.Breadcrumb);
        var document = await new DocxTextExtractor().ExtractAsync(item,
            new("word", "chunks", 1000000, new(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance), Token);
        Assert.Equal(hit.Text, document.Text[hit.CharStart!.Value..hit.CharEnd!.Value]);
        var annotation = Assert.Single(RagCitations.Build("Text [1]", [hit with { Ordinal = 1 }]));
        Assert.Equal(hit.Text, annotation.Snippet);
        var marker = Assert.IsType<TextSpanAnnotatedRegion>(Assert.Single(annotation.AnnotatedRegions!));
        Assert.Equal(5, marker.StartIndex);
        Assert.Equal(8, marker.EndIndex);
    }

    [Fact]
    public async Task Csv_citation_displays_the_header_but_points_to_the_original_record()
    {
        const string data = "part,count\n\"gear\nset\",2";
        var item = new DocumentSourceItem("stock.csv", IngestionMediaTypes.PlainText,
            _ => ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(data))));
        var result = await _provider.GetRequiredService<IIngestionPipeline>()
            .RunAsync(IngestionSource.Items([item], "inventory"), cancellationToken: Token);
        Assert.Equal(1, result.ChunksAdded);
        var hit = Assert.Single(await Retriever.RetrieveAsync("gear", new() { Scope = new(["inventory"]) }, Token));
        Assert.Equal(data, hit.Text);
        Assert.Equal("\"gear\nset\",2", data[hit.CharStart!.Value..hit.CharEnd!.Value]);
        Assert.Equal(data, Assert.Single(RagCitations.Build("[1]", [hit with { Ordinal = 1 }])).Snippet);
    }

    [Fact]
    public async Task Invalid_unicode_cannot_alias_a_literal_replacement_character_in_SQLite()
    {
        const string valid = "area-\uFFFD";
        const string invalid = "area-\uD800";
        var source = IngestionSource.Single("one", "text/plain",
            _ => ValueTask.FromResult<Stream>(new MemoryStream("Private details"u8.ToArray())), valid);
        var pipeline = _provider.GetRequiredService<IIngestionPipeline>();
        Assert.Equal(1, (await pipeline.RunAsync(source, cancellationToken: Token)).ChunksAdded);

        await Assert.ThrowsAsync<EdgeRagException>(() =>
            Retriever.RetrieveAsync("details", new() { Scope = new([invalid]) }, Token).AsTask());
        var hit = Assert.Single(await Retriever.RetrieveAsync("details", new() { Scope = new([valid]) }, Token));
        Assert.Equal(new ScopedDocument(valid, "one"), hit.Document);
    }

    [Fact]
    public async Task Singleton_retriever_follows_cutover_and_preserves_scope()
    {
        var retriever = Retriever;
        var request = new RetrievalRequest { Scope = new(["scope-a"]), Keywords = ["warranty"] };
        Assert.NotEmpty(await retriever.RetrieveAsync("warranty", request, Token));
        var replacement = IngestionSource.Single("same", "text/plain",
            _ => ValueTask.FromResult<Stream>(new MemoryStream("Updated warranty"u8.ToArray())), "scope-a");
        var plan = new IndexRebuild("replacement", [replacement], [new("warranty", "scope-a", "same")])
        {
            Removed = [("scope-a", "other"), ("scope-a", "blocked"), ("scope-b", "same"), ("scope-b", "other")],
        };
        await _provider.GetRequiredService<IngestionIndex>().RebuildAsync(plan, cancellationToken: Token);
        var hit = Assert.Single(await retriever.RetrieveAsync("warranty", request, Token));
        Assert.Equal("Updated warranty", hit.Text);
        Assert.Empty(await retriever.RetrieveAsync("warranty", new() { Scope = new(["scope-b"]) }, Token));
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync().ConfigureAwait(true);
        _generator.Dispose();
        _directory.Delete(recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restricts_both_candidate_sets_before_ranking(bool hybrid)
    {
        var request = new RetrievalRequest { Top = 2, Keywords = hybrid ? ["warranty"] : [] };
        var nearest = await Retriever.RetrieveAsync("warranty", request, Token);
        Assert.Equal(2, nearest.Count);
        Assert.All(nearest, hit => Assert.Equal("scope-b", hit.Document!.SourceId));
        var hits = await Retriever.RetrieveAsync("warranty", new()
        {
            Top = 2,
            Keywords = request.Keywords,
            Scope = new(["scope-a"]),
        }, Token);
        Assert.Equal(2, hits.Count);
        Assert.All(hits, hit =>
        {
            Assert.Equal("scope-a", hit.Document!.SourceId);
            Assert.NotEqual("blocked", hit.Document.DocumentId);
            Assert.Equal(hybrid ? RetrievalScoreKind.Relevance : RetrievalScoreKind.Distance, hit.ScoreKind);
            Assert.Null(hit.Record);
            Assert.Null(hit.Page);
            Assert.Equal(32, hit.Id.Length);
        });
        var pairs = await Retriever.RetrieveAsync("warranty", new()
        {
            Keywords = request.Keywords,
            Scope = new(documents: [new("scope-a", "same"), new("scope-b", "other")]),
        }, Token);
        Assert.Equal(2, pairs.Count);
        Assert.Contains(pairs, hit => hit.Document == new ScopedDocument("scope-a", "same"));
        Assert.Contains(pairs, hit => hit.Document == new ScopedDocument("scope-b", "other"));

        var subset = await Retriever.RetrieveAsync("warranty", new()
        {
            Keywords = request.Keywords,
            Scope = new(["scope-a"], [new("scope-a", "same"), new("scope-b", "same"), new("scope-a", "blocked")]),
        }, Token);
        Assert.Equal(new ScopedDocument("scope-a", "same"), Assert.Single(subset).Document);
        Assert.Empty(await Retriever.RetrieveAsync("warranty", new()
        {
            Keywords = request.Keywords,
            Scope = new(["scope-b"], [new("scope-a", "same")]),
        }, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_turns_keep_context_sources_and_citations_separate(bool cancel)
    {
        using var logs = new RecordingLoggerFactory(LogLevel.Debug);
        using var alpha = new FakeChatClient("Answer [1].");
        using var beta = new FakeChatClient("Other [1].");
        using var a = new RagChatClient(alpha, Retriever, new() { RequireScope = true }, logs);
        using var b = new RagChatClient(beta, Retriever, new() { RequireScope = true }, logs);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = a.GetResponseAsync("hold", Select("scope-a"), cts.Token);
        await _generator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var second = await b.GetResponseAsync("warranty", Select("scope-b"), Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        Check(second, beta, "scope-b", "Beta", "Alpha");
        if (cancel)
        {
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.Equal(0, alpha.CallCount);
        }
        else
        {
            _generator.Release.SetResult();
            Check(await first.ConfigureAwait(true), alpha, "scope-a", "Alpha", "Beta");
        }

        Check(await a.GetResponseAsync("warranty", Select("scope-b"), Token), alpha, "scope-b", "Beta", "Alpha");
        Assert.DoesNotContain(logs.Records, r => PrivateValues
            .Any(value => r.Message.Contains(value, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Unknown_filter_column_stops_scoped_turn_without_retry()
    {
        var store = _provider.GetRequiredService<EdgeVectorStore>();
        using var collection = store.GetDynamicCollection("chunks", IngestionSchema.BuildDefinition(
            4, Microsoft.Extensions.VectorData.DistanceFunction.CosineDistance, fullTextIndexed: true));
        var retriever = new VectorStoreRetriever<object, Dictionary<string, object?>>(collection,
            _ => new("wrong", "wrong"), o => o.ScopeFilter = scope =>
                row => (string)row["undeclared"]! == scope.Documents![0].SourceId);
        using var inner = new FakeChatClient("ungrounded");
        using var client = new RagChatClient(inner, retriever, new() { ContinueOnRetrievalFailure = true });
        var failure = await Assert.ThrowsAsync<EdgeRagException>(() =>
            client.GetResponseAsync("warranty", Select("scope-a"), Token));
        Assert.DoesNotContain("scope-a", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task Extractive_and_model_clients_cite_the_same_trimmed_source()
    {
        static void Configure(RagOptions options)
        {
            options.TokenCounter = s => s.Contains("Extra", StringComparison.Ordinal) ? 2 : 1;
            options.MaxContextTokens = 1;
            options.KeywordExtractor = _ => [];
        }

        using var inner = new FakeChatClient("Answer [1].");
        using var model = new ChatClientBuilder(inner).UseRag(configure: Configure).Build(_provider);
        using var extractive = new ChatClientBuilder(new ExtractiveChatClient()).UseRag(configure: Configure).Build(_provider);
        var options = new ChatOptions().SetRetrievalScope(new(["scope-a"]));
        var answer = await model.GetResponseAsync("warranty", options, Token);
        Check(answer, inner, "scope-a", "Alpha", "Extra");
        var quoted = await extractive.GetResponseAsync("warranty", options, Token);
        var hit = Source(quoted);
        Assert.Equal(Source(answer).Id, hit.Id);
        Assert.Contains(hit.Text, quoted.Text, StringComparison.Ordinal);
        CheckCitation(quoted, hit);
    }

    private static ChatOptions Select(string id) =>
        new ChatOptions().SetRetrievalScope(new(documents: [new(id, "same")]));

    private static RagSource Source(ChatResponse response) =>
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<RagSource>>(
            response.AdditionalProperties![RagCitations.SourcesPropertyKey]));

    private static void Check(ChatResponse response, FakeChatClient client, string id, string allowed, string denied)
    {
        var source = Source(response);
        Assert.Equal(new ScopedDocument(id, "same"), source.Document);
        Assert.Equal(source.Id, Assert.Single(client.LastSources).Id);
        Assert.Null(client.LastSources[0].Document);
        Assert.False(client.LastOptions!.AdditionalProperties!.ContainsKey(RetrievalScope.PropertyKey));
        var context = string.Join(" ", client.LastMessages.Select(m => m.Text));
        Assert.Contains(allowed, context, StringComparison.Ordinal);
        Assert.DoesNotContain(denied, context, StringComparison.Ordinal);
        Assert.DoesNotContain("/private", context, StringComparison.Ordinal);
        Assert.Equal(id == "scope-a" ? new Uri("https://example.org/guide") : null, source.Uri);
        CheckCitation(response, source);
    }

    private static void CheckCitation(ChatResponse response, RagSource source)
    {
        Assert.Equal(1, source.Ordinal);
        var citation = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<TextContent>()
            .SelectMany(t => t.Annotations ?? []).OfType<CitationAnnotation>());
        Assert.Equal(source.Id, citation.FileId);
        Assert.Equal(source.Text, citation.Snippet);
        Assert.Equal(source.Uri, citation.Url);
        Assert.Equal(source.Title, citation.Title);
        var span = Assert.IsType<TextSpanAnnotatedRegion>(Assert.Single(citation.AnnotatedRegions!));
        Assert.Equal("[1]", response.Text[span.StartIndex!.Value..span.EndIndex!.Value]);
    }

    private sealed class Generator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var result = new GeneratedEmbeddings<Embedding<float>>();
            foreach (var value in values)
            {
                if (value == "hold")
                {
                    Entered.TrySetResult();
                    await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                var y = value.StartsWith("Alpha", StringComparison.Ordinal) ? 1f :
                    value.StartsWith("Extra", StringComparison.Ordinal) ? 2f : 0f;
                result.Add(new Embedding<float>(new float[] { 1, y, 0, 0 }));
            }

            return result;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("test", defaultModelDimensions: 4) : null;

        public void Dispose() { }
    }
}
