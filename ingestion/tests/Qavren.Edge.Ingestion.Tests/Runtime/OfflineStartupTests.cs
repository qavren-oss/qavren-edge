using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Qavren.Edge.Diagnostics;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Onnx;
using Qavren.Edge.Onnx;
using Qavren.Edge.Tests.Fixtures;
using Qavren.Edge.VectorData;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Runtime;

public sealed class OfflineStartupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly byte[] s_graph = Convert.FromBase64String(TinyModels.HiddenStates);
    private static readonly byte[] s_vocab = "[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\nhello\nworld\n"u8.ToArray();

    private static EmbeddingPreset Preset(string id) => EmbeddingPresets.MiniLmL6V2Int8 with
    {
        Id = id,
        Dimensions = 4,
        MaxSequenceLength = 128,
        SequenceBuckets = [8, 128],
        TokenTypeIdsName = null,
        ModelFile = "model.onnx",
        TokenizerFile = "vocab.txt",
        Manifest = new OnnxModelManifest
        {
            ModelId = id,
            GraphFile = "model.onnx",
            SpdxLicense = "Apache-2.0",
            HuggingFaceRepo = "tests/tiny",
            HuggingFaceRevision = new string('a', 40),
            Files =
            [
                new("model.onnx", OnnxModelFileRole.Graph, s_graph.Length, Convert.ToHexStringLower(SHA256.HashData(s_graph))),
                new("vocab.txt", OnnxModelFileRole.Vocabulary, s_vocab.Length, Convert.ToHexStringLower(SHA256.HashData(s_vocab))),
            ],
        },
    };

    private sealed class Handler : HttpMessageHandler
    {
        public int Requests;
        public bool CorruptVocabulary { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            var graph = request.RequestUri!.AbsolutePath.EndsWith("model.onnx", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(graph ? s_graph : CorruptVocabulary ? new byte[s_vocab.Length] : s_vocab),
            });
        }
    }

    private ServiceProvider Build(HttpClient client, Action<EdgeBuilder>? configure = null) => IngestionTestHost.Build(
        edge =>
        {
            edge.AddOnnxEmbeddings(o => o.Preset = Preset("tiny"))
                .AddVectorStore()
                .AddIngestion(1, o =>
                {
                    o.Dimensions = 4;
                    // The tiny graph's embeddings are near-collinear (SP3 §14.3).
                    o.DistanceFunction = DistanceFunction.EuclideanDistance;
                })
                .AddOnnxIngestion();
            configure?.Invoke(edge);
        },
        services => services.AddSingleton(client), _root.FullName, pooling: false);

    [Fact]
    public async Task Empty_install_can_query_sqlite_and_manage_state_without_any_transfer()
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler);
        using (var initial = Build(client))
        {
            await initial.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);
            var declined = initial.GetRequiredService<IEmbeddingModelProvisioner>().Plan();
            Assert.False(declined.IsProvisioned);
            Assert.Equal(0, handler.Requests);
        }

        using var services = Build(client);
        await services.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);
        Assert.Equal(0, handler.Requests);
        var pipeline = services.GetRequiredService<IIngestionPipeline>();
        var status = await pipeline.GetStatusAsync(ct: Token);
        Assert.True(status.RecipePending);
        Assert.Equal(0, status.DocumentCount);
        var source = new RecordingSource().Add("a.txt", "hello world");
        await Assert.ThrowsAsync<EdgeModelProvisioningException>(() => pipeline.RunAsync(source, cancellationToken: Token));
        Assert.Empty(source.Opens);
        Assert.Null((await pipeline.GetStatusAsync(ct: Token)).LastRunId);
        await Assert.ThrowsAsync<EdgeModelProvisioningException>(() => pipeline.GetRecipeAsync(Token).AsTask());
        await Assert.ThrowsAsync<EdgeModelProvisioningException>(() =>
            services.GetRequiredService<IOnnxSessionHost>().AcquireAsync("tiny", Token).AsTask());
        await Assert.ThrowsAsync<EdgeModelProvisioningException>(() =>
            services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>().GenerateAsync(["hello"], cancellationToken: Token));
        await Assert.ThrowsAsync<EdgeModelProvisioningException>(() => SearchAsync(services));
        Assert.Equal(0, await pipeline.RemoveSourceAsync("missing", ct: Token));
        Assert.Equal(0, await pipeline.RemoveDocumentAsync("missing", "missing", ct: Token));
        _ = services.GetRequiredService<IEdgeDiagnostics>().Report();
        Assert.Equal(0, handler.Requests);
    }

    private static async Task<int> SearchAsync(IServiceProvider services)
    {
        var collection = services.GetRequiredService<EdgeVectorStore>().GetDynamicCollection(
            "chunks", IngestionSchema.BuildDefinition(4, DistanceFunction.EuclideanDistance, true));
        var hits = 0;
        await foreach (var hit in collection.SearchAsync("hello", 1, cancellationToken: Token).ConfigureAwait(true))
        {
            Assert.Contains("hello", IngestedChunk.FromRecord(hit.Record).Text, StringComparison.Ordinal);
            hits++;
        }

        return hits;
    }

    [Fact]
    public async Task One_approval_enables_ingestion_and_search_without_authorizing_another_model()
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler);
        using (var services = Build(client, edge => edge.AddOnnxEmbeddings("other", o => o.Preset = Preset("other"))))
        {
            var a = services.GetRequiredService<IEmbeddingModelProvisioner>();
            var b = services.GetRequiredKeyedService<IEmbeddingModelProvisioner>("other");
            var plan = a.Plan();
            Assert.False(plan.IsProvisioned);
            Assert.Equal(s_graph.Length + s_vocab.Length, plan.BytesToTransfer);
            Assert.False(Directory.Exists(Path.Combine(_root.FullName, "models")));
            await services.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);
            await Assert.ThrowsAsync<EdgeModelProvisioningException>(() => b.ProvisionAsync(plan, cancellationToken: Token).AsTask());
            Assert.Equal(0, handler.Requests);

            var approvals = Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                a.ProvisionAsync(plan, cancellationToken: Token).AsTask()));
            await Assert.ThrowsAsync<EdgeModelProvisioningException>(() =>
                services.GetRequiredKeyedService<IEmbeddingGenerator<string, Embedding<float>>>("other")
                    .GenerateAsync(["hello"], cancellationToken: Token));
            await approvals.ConfigureAwait(true);
            Assert.True(a.Plan().IsProvisioned);
            Assert.False(b.Plan().IsProvisioned);
            var pipeline = services.GetRequiredService<IIngestionPipeline>();
            var recipes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => pipeline.GetRecipeAsync(Token).AsTask()));
            Assert.All(recipes, recipe => Assert.Same(recipes[0], recipe));
            var vectors = await services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()
                .GenerateAsync(["hello world"], cancellationToken: Token);
            Assert.Equal(4, vectors[0].Vector.Length);
            var result = await pipeline.RunAsync(new RecordingSource().Add("a.txt", "hello world"), cancellationToken: Token);
            Assert.True(result.DocumentsIndexed == 1,
                $"{result.Outcome} {result.SuspendReason} {string.Join(", ", result.Documents)}");
            Assert.False((await pipeline.GetStatusAsync(ct: Token)).RecipePending);
            Assert.Equal(1, await SearchAsync(services));
        }

        using var restarted = Build(client);
        await restarted.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);
        Assert.Equal(1, await SearchAsync(restarted));
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task A_failed_digest_leaves_no_marker_and_restart_reuses_only_verified_bytes()
    {
        using (var handler = new Handler { CorruptVocabulary = true })
        using (var client = new HttpClient(handler))
        using (var services = Build(client, edge => edge.AddHuggingFaceModelSource(o => o.MaxAttempts = 1)))
        {
            var provisioner = services.GetRequiredService<IEmbeddingModelProvisioner>();
            var error = await Assert.ThrowsAsync<EdgeModelProvisioningException>(() =>
                provisioner.ProvisionAsync(provisioner.Plan(), cancellationToken: Token).AsTask());
            Assert.Equal(EdgeErrorCode.ModelHashMismatch, error.Code);
            Assert.Empty(_root.EnumerateFiles(".qavren-model.json", SearchOption.AllDirectories));
        }

        using var resumed = new Handler();
        using var http = new HttpClient(resumed);
        using var restarted = Build(http);
        await restarted.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);
        var retry = restarted.GetRequiredService<IEmbeddingModelProvisioner>();
        var plan = retry.Plan();
        Assert.False(plan.IsProvisioned);
        Assert.Equal(s_graph.Length, plan.UnverifiedBytes);
        Assert.Equal(s_vocab.Length, plan.BytesToTransfer);
        Assert.Equal(0, resumed.Requests);
        await retry.ProvisionAsync(plan, cancellationToken: Token);
        Assert.True(retry.Plan().IsProvisioned);
        Assert.Equal(1, resumed.Requests);
    }

    [Fact]
    public async Task Bundled_files_and_verified_restart_work_offline_with_a_shared_model()
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler);
        using (var services = Build(client, edge => edge
            .AddOnnxEmbeddings("shared", o => o.Preset = Preset("tiny"))
            .AddBundledModelSource((path, _) =>
                ValueTask.FromResult<Stream>(new MemoryStream(path == "model.onnx" ? s_graph : s_vocab)))))
        {
            await services.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);
            Assert.True(services.GetRequiredKeyedService<IEmbeddingModelProvisioner>("shared").Plan().IsProvisioned);
            var pipeline = services.GetRequiredService<IIngestionPipeline>();
            var run = await pipeline.RunAsync(new RecordingSource().Add("hello.txt", "hello world"), cancellationToken: Token);
            Assert.Equal(1, run.DocumentsIndexed);
            Assert.Equal(1, await SearchAsync(services));
        }

        using var restarted = Build(client);
        await restarted.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);
        Assert.Equal(1, await SearchAsync(restarted));
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task Removing_the_model_after_recipe_preparation_still_blocks_writes()
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler);
        using var services = Build(client);
        var pipeline = services.GetRequiredService<IIngestionPipeline>();
        var provisioner = services.GetRequiredService<IEmbeddingModelProvisioner>();
        await provisioner.ProvisionAsync(provisioner.Plan(), cancellationToken: Token);
        await pipeline.GetRecipeAsync(Token);
        await services.GetRequiredService<IOnnxModelStore>().RemoveAsync("tiny", Token);

        var source = new RecordingSource().Add("a.txt", "hello");
        await Assert.ThrowsAsync<EdgeModelProvisioningException>(() => pipeline.RunAsync(source, cancellationToken: Token));
        Assert.Empty(source.Opens);
        Assert.Null((await pipeline.GetStatusAsync(ct: Token)).LastRunId);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task A_query_only_generator_cannot_write_documents_under_the_document_prefix()
    {
        using var services = IngestionTestHost.Build(edge => edge
            .AddOnnxEmbeddings(o =>
            {
                o.Preset = Preset("tiny") with { QueryPrefix = "query: ", DocumentPrefix = "document: " };
                o.DefaultInputKind = EmbeddingInputKind.Query;
            })
            .AddVectorStore()
            .AddIngestion(1, o => o.Dimensions = 4)
            .AddOnnxIngestion(), root: _root.FullName, pooling: false);
        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() =>
            services.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token).AsTask());
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, error.Code);
    }

    [Theory]
    [InlineData("tokenizer")]
    [InlineData("session")]
    [InlineData("required")]
    public async Task Explicit_startup_requirements_fail_locally(string mode)
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler);
        using var services = Build(client, edge =>
        {
            _ = mode switch
            {
                "tokenizer" => edge.WarmUpEmbeddingsAtStartup(),
                "session" => edge.WarmUpSessionAtStartup("tiny"),
                _ => edge.ProvisionModelAtStartup("tiny"),
            };
        });
        var error = await Assert.ThrowsAsync<EdgeModelProvisioningException>(() =>
            services.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token).AsTask());
        Assert.Equal(EdgeErrorCode.ModelNotProvisioned, error.Code);
        Assert.Equal(0, handler.Requests);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
