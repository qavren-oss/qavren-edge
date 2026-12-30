using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Onnx;
using Qavren.Edge.Ingestion.Tests.Evaluation;
using Qavren.Edge.Ingestion.Tests.Integration;
using Qavren.Edge.Onnx;
using Qavren.Edge.Sqlite;
using Qavren.Edge.Sqlite.Native;
using Qavren.Edge.VectorData;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Tier3;

/// <summary>
/// Spec 14.5, tier 3: the real int8 MiniLM at the HF revision SP2 pins and caches by SHA-256,
/// through the real four-call shape - <c>AddOnnxEmbeddings</c>, <c>AddVectorStore</c>,
/// <c>AddIngestion</c>, <c>AddOnnxIngestion</c> - over the twenty-document <c>prose</c> subset of
/// <c>fixtures/retrieval-eval.json</c>. A known query's top-3 contains the expected chunk, and the
/// reported score agrees with an independently computed cosine distance to 1e-3. Retrieval QUALITY
/// is not obtainable from a 4-dim fixture model and must never gate a PR, which is why this is
/// guarded on <c>QAVREN_EDGE_TIER3</c> at runtime.
/// </summary>
public sealed class RealModelRetrievalTests
{
    private const double CosineTolerance = 1e-3;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact(
        Skip = "QAVREN_EDGE_TIER3 or QAVREN_EDGE_MODEL_DIR not set",
        SkipUnless = nameof(Tier3Available.WithModel),
        SkipType = typeof(Tier3Available))]
    public async Task A_known_query_ranks_the_expected_chunk_in_the_top_three_with_a_cosine_score_the_test_can_recompute()
    {
        var proseCorpus = RetrievalEvalFixture.LoadDefault()
            .Documents
            .Where(d => string.Equals(d.SourceId, "prose", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(20, proseCorpus.Length);

        var staged = Tier3Available.StagedModelDirectory!;
        var root = IntegrationHost.NewRoot();
        Directory.CreateDirectory(root);
        var modelPaths = new ScratchModelPaths(root);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEdgePaths>(new ScratchPaths(root));
        services.AddQavrenEdge(edge => edge
            .UseSqliteNative()
            .AddSqlite(o =>
            {
                o.DatabaseName = "tier3.db";
                o.Directory = root;
            })
            .UseModelPaths(modelPaths)
            .AddOnnxEmbeddings(o =>
            {
                o.Preset = EmbeddingPresets.MiniLmL6V2Int8;

                // Nothing here can download: a FileOnnxModelSource over the staged directory means
                // the HTTP source is never in the container at all (SP2's Tier3Host idiom).
                o.ModelSource = new FileOnnxModelSource(modelPaths, staged);
            })
            .AddVectorStore()
            .AddIngestion(migrationVersion: 1)
            .AddOnnxIngestion());

        try
        {
            using var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);

            var source = IngestionSource.Items(
                proseCorpus.Select(d =>
                {
                    var bytes = Encoding.UTF8.GetBytes(d.RawText);
                    return new DocumentSourceItem(
                        d.DocumentId,
                        d.MediaType,
                        _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)),
                        SizeBytes: bytes.Length);
                }).ToList(),
                "prose");

            var result = await provider.GetRequiredService<IIngestionPipeline>().RunAsync(source, cancellationToken: Token);

            Assert.Equal(IngestionRunOutcome.Completed, result.Outcome);
            Assert.Equal(proseCorpus.Length, result.DocumentsIndexed);
            Assert.Empty(result.Failures);

            var store = provider.GetRequiredService<VectorStore>();
            var chunks = store.GetDynamicCollection(
                "chunks", IngestionSchema.BuildDefinition(384, DistanceFunction.CosineDistance, fullTextIndexed: true));

            const string Query = "a leaking roof after a storm";
            var hits = await chunks
                .SearchAsync(Query, top: 3, new VectorSearchOptions<Dictionary<string, object?>> { IncludeVectors = true }, Token)
                .ToListAsync(Token);

            Assert.Equal(3, hits.Count);
            var ranked = hits.Select(h => IngestedChunk.FromRecord(h.Record).DocumentId).ToList();
            Assert.Contains("roof.txt", ranked);
            TestContext.Current.TestOutputHelper?.WriteLine(
                "top-3 for '" + Query + "': " + string.Join(", ", hits.Select(h =>
                    string.Format(CultureInfo.InvariantCulture, "{0} ({1:F4})", IngestedChunk.FromRecord(h.Record).DocumentId, h.Score))));

            // The score is vec0's cosine DISTANCE. Recompute it from the query embedding and the
            // stored vector: MiniLM carries no prefixes, so the document generator embeds the query
            // exactly as the store's query sibling did. 1e-3, not equality - ORT CPU bit-determinism
            // across hosts is not established.
            var generator = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var query = (await generator.GenerateAsync([Query], cancellationToken: Token))[0].Vector;
            foreach (var hit in hits)
            {
                var stored = (ReadOnlyMemory<float>)hit.Record[IngestionColumns.Embedding]!;
                var distance = 1.0 - Cosine(query.Span, stored.Span);
                Assert.NotNull(hit.Score);
                Assert.True(
                    Math.Abs(hit.Score.Value - distance) < CosineTolerance,
                    $"{IngestedChunk.FromRecord(hit.Record).DocumentId}: reported {hit.Score.Value:F6}, recomputed {distance:F6}");
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            IntegrationHost.DeleteRoot(root);
        }
    }

    private static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        Assert.Equal(a.Length, b.Length);

        double dot = 0, left = 0, right = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            left += (double)a[i] * a[i];
            right += (double)b[i] * b[i];
        }

        var magnitude = Math.Sqrt(left) * Math.Sqrt(right);
        return magnitude == 0 ? 0 : dot / magnitude;
    }

    private sealed class ScratchPaths(string root) : IEdgePaths
    {
        public string Data => root;

        public string Cache => Path.Combine(root, "cache");
    }

    private sealed class ScratchModelPaths(string root) : IEdgeModelPaths
    {
        public string Models => Ensure("models");

        public string OrtCache => Ensure("ort-cache");

        private string Ensure(string leaf)
        {
            var directory = Path.Combine(root, leaf);
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
