using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Rag;
using Qavren.Edge.Sqlite;
using Qavren.Edge.Sqlite.Native;
using Qavren.Edge.VectorData;
using Xunit;

namespace Qavren.Edge.Ingestion.Rag.Tests;

/// <summary>
/// Selected metadata, end to end: a host filter over an access field and a citation title from a
/// display field, both following a metadata-only change with no embedding call.
/// </summary>
public sealed class MetadataRetrievalTests : IAsyncDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly Generator _generator = new();
    private readonly ServiceProvider _provider;

    public MetadataRetrievalTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEmbeddingGenerator>(_generator);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_generator);
        services.AddQavrenEdge(edge => edge.UseSqliteNative()
            .AddSqlite(o =>
            {
                o.Directory = _directory.FullName;
                o.DatabaseName = "metadata.db";
                o.Pooling = false;
            })
            .AddVectorStore(o => o.Rrf.CandidateMultiplier = 1)
            .AddIngestion(1, o =>
            {
                o.Model = new("test", 4, 256, "Mean") { EmbeddingRevision = "v1" };
                o.SkipUnchangedByTimestamp = true;
                o.MetadataFields.Add(new("tenant", IngestionMetadataKind.Access) { IsIndexed = true });
                o.MetadataFields.Add(new("title"));
                o.MetadataMigrationVersion = 3;
            })
            .UseChunkTokenizer(_ =>
            {
                using var vocab = new MemoryStream("[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\n"u8.ToArray());
                return EdgeTokenCounter.CreateWordPiece(vocab, 256);
            })
            .AddIngestionRetriever("chunks", o =>
            {
                o.Filter = row => (string)row["tenant"]! == "red";
                o.Title = chunk => chunk.Metadata.GetValueOrDefault("title") as string;
            }));
        _provider = services.BuildServiceProvider();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync().ConfigureAwait(true);
        _directory.Delete(recursive: true);
    }

    [Fact]
    public async Task A_metadata_only_change_moves_the_filter_and_the_citation_without_embedding()
    {
        await RunAsync(Item("moved", "blue", "Draft"), Item("neighbour", "red", "Handbook"));
        Assert.Equal("neighbour|Handbook", await RetrieveAsync());

        var ingestCalls = _generator.Calls;
        var run = await RunAsync(Item("moved", "red", "Guide"), Item("neighbour", "red", "Handbook"));

        Assert.Equal(0, run.EmbedCalls);
        Assert.Equal(ingestCalls, _generator.Calls);
        Assert.Equal(1, run.DocumentsSkipped);
        Assert.Equal("moved|Guide,neighbour|Handbook", await RetrieveAsync());
    }

    /// <summary>What the host filter lets through, as <c>document|title</c> in document order.</summary>
    private async Task<string> RetrieveAsync()
    {
        var hits = await _provider.GetRequiredService<IEdgeRetriever>().RetrieveAsync(
            "warranty", new RetrievalRequest { Scope = new(["corpus"]), Top = 5 }, Token).ConfigureAwait(true);
        return string.Join(',', hits.Select(h => h.Document!.DocumentId + "|" + h.Title).Order(StringComparer.Ordinal));
    }

    private async Task<IngestionRunResult> RunAsync(params DocumentSourceItem[] items)
    {
        var result = await _provider.GetRequiredService<IIngestionPipeline>()
            .RunAsync(IngestionSource.Items(items, "corpus"), cancellationToken: Token).ConfigureAwait(true);
        Assert.Equal(IngestionRunOutcome.Completed, result.Outcome);
        return result;
    }

    private static DocumentSourceItem Item(string id, string tenant, string title)
    {
        var bytes = Encoding.UTF8.GetBytes(id + " warranty details.");
        return new(id, IngestionMediaTypes.PlainText, _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)))
        {
            SizeBytes = bytes.Length,
            LastModifiedUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = tenant, ["title"] = title },
        };
    }

    private sealed class Generator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public int Calls { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1, 0, 0, 0 }))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("test", defaultModelDimensions: 4) : null;

        public void Dispose()
        {
        }
    }
}
