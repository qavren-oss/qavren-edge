using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Benchmarks.Chat;
using Qavren.Edge.Benchmarks.Embeddings;
using Qavren.Edge.Benchmarks.Infrastructure;
using Qavren.Edge.Chat;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Onnx;

namespace Qavren.Edge.Benchmarks;

/// <summary>File-backed HTTP replay. Each foreground retry gets a fresh store over the same scratch root.</summary>
internal static class TransferStudy
{
    public static async Task RunAsync()
    {
        Console.WriteLine("model scenario completed_bytes body_bytes repeated_bytes retries elapsed_ms");
        await MeasureAsync(EmbeddingPresets.MiniLmL6V2Int8.Manifest, EmbeddingBenchmarks.ModelDirVariable).ConfigureAwait(false);
        await MeasureAsync(ChatPresets.Qwen3_600MInt4.Manifest, ChatBenchmarks.ModelDirVariable).ConfigureAwait(false);
    }

    private static async Task MeasureAsync(OnnxModelManifest manifest, string variable)
    {
        var directory = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException($"Stage the pinned files in {variable}.");
        }

        foreach (var file in manifest.Files)
        {
            var info = new FileInfo(Path.Combine(directory, file.RelativePath));
            if (!info.Exists || info.Length != file.SizeBytes)
            {
                throw new InvalidDataException($"Check {file.RelativePath} in {variable}.");
            }
        }

        var largest = manifest.Files.MaxBy(file => file.SizeBytes)!;
        var preceding = manifest.Files.TakeWhile(f => f != largest).Sum(f => f.SizeBytes);
        foreach (var scenario in new[] { "uninterrupted", "range", "restart" })
        {
            var paths = ScratchPaths.Create("transfer");
            try
            {
                long[] stops = scenario == "uninterrupted" ? [] : [largest.SizeBytes / 4, largest.SizeBytes * 3 / 4];
                long received = 0;
                var clock = Stopwatch.StartNew();
                for (var attempt = 0; attempt <= stops.Length; attempt++)
                {
                    using var stop = new CancellationTokenSource();
                    var offset = attempt == 0 ? 0 : stops[attempt - 1];
                    var cut = attempt == stops.Length ? largest.SizeBytes : stops[attempt];
                    var replay = new Replay(directory, manifest, largest, offset, cut, scenario == "range", stop);
                    using var client = new HttpClient(replay);
                    var provider = Open(paths, client);
                    await using var scope = provider.ConfigureAwait(false);
                    try
                    {
                        var remaining = manifest.TotalSizeBytes - (offset == 0 ? 0 : preceding + offset);
                        var model = await ProvisionAsync(provider, manifest, remaining, stop.Token).ConfigureAwait(false);
                        clock.Stop();
                        if (attempt != stops.Length || !provider.GetRequiredService<IOnnxModelStore>().IsProvisioned(manifest))
                        {
                            throw new InvalidOperationException("Unexpected readiness.");
                        }

                        foreach (var file in manifest.Files)
                        {
                            using var stream = File.OpenRead(model.Files[file.RelativePath]);
                            var digest = await SHA256.HashDataAsync(stream).ConfigureAwait(false);
                            if (!string.Equals(Convert.ToHexString(digest), file.Sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidDataException("Published digest differs from the pinned manifest.");
                            }
                        }
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested && attempt < stops.Length)
                    {
                        if (provider.GetRequiredService<IOnnxModelStore>().IsProvisioned(manifest))
                        {
                            throw new InvalidOperationException("Partial bundle marked ready.");
                        }
                    }

                    received += replay.Bytes;
                }

                // A new store must accept the complete bundle without a single request.
                using var offline = new HttpClient(new RefuseRequests());
                var reopened = Open(paths, offline);
                await using var cleanup = reopened.ConfigureAwait(false);
                await ProvisionAsync(reopened, manifest, 0, CancellationToken.None).ConfigureAwait(false);

                var repeated = received - manifest.TotalSizeBytes;
                if (repeated != (scenario == "restart" ? stops.Sum() : 0))
                {
                    throw new InvalidDataException("Unexpected retransmission.");
                }

                Console.WriteLine($"{manifest.ModelId} {scenario} {manifest.TotalSizeBytes} {received} {repeated} {stops.Length} {clock.ElapsedMilliseconds}");
            }
            finally
            {
                paths.Delete();
            }
        }
    }

    private static ServiceProvider Open(ScratchPaths paths, HttpClient client)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEdgePaths>(paths);
        services.AddSingleton(client);
        services.AddQavrenEdge(edge => edge.UseModelPaths(new DefaultEdgeModelPaths(paths))
            .AddHuggingFaceModelSource(o => o.MaxAttempts = 1)
            .AddOnnxEmbeddings(o => o.Preset = EmbeddingPresets.MiniLmL6V2Int8)
            .AddOnnxChat(ChatPresets.Qwen3_600MInt4));
        return services.BuildServiceProvider();
    }

    private static ValueTask<ProvisionedModel> ProvisionAsync(IServiceProvider provider, OnnxModelManifest manifest,
        long expectedRemaining, CancellationToken token)
    {
        if (manifest == ChatPresets.Qwen3_600MInt4.Manifest)
        {
            var chat = provider.GetRequiredService<IChatModelProvisioner>();
            CheckPlan(chat.Plan().BytesToTransfer, expectedRemaining);
            return chat.ProvisionAsync(cancellationToken: token);
        }

        var embedding = provider.GetRequiredService<IEmbeddingModelProvisioner>();
        var plan = embedding.Plan();
        CheckPlan(plan.BytesToTransfer, expectedRemaining);
        return embedding.ProvisionAsync(plan, cancellationToken: token);
    }

    private static void CheckPlan(long quoted, long expected)
    {
        if (quoted != expected)
        {
            throw new InvalidDataException($"Quoted {quoted} bytes instead of {expected}.");
        }
    }

    private sealed class RefuseRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A verified bundle attempted a download.");
    }

    private sealed class Replay(string directory, OnnxModelManifest manifest, OnnxModelFile largest,
        long offset, long cut, bool acceptRange, CancellationTokenSource stop) : HttpMessageHandler
    {
        public long Bytes { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = manifest.Files.Single(f => request.RequestUri!.AbsolutePath ==
                $"/{manifest.HuggingFaceRepo}/resolve/{manifest.HuggingFaceRevision}/{f.RelativePath}");
            var requested = request.Headers.Range?.Ranges.Single().From ?? 0;
            if (requested != (file == largest ? offset : 0))
            {
                throw new InvalidDataException("Unexpected range offset after reopening.");
            }

            var start = acceptRange ? requested : 0;
            var body = new Body(Path.Combine(directory, file.RelativePath), file == largest ? cut : file.SizeBytes,
                stop, count => Bytes += count)
            { Position = start };
            var response = new HttpResponseMessage(start == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(body),
            };
            if (start > 0)
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, file.SizeBytes - 1, file.SizeBytes);
            }

            return Task.FromResult(response);
        }
    }

    private sealed class Body(string path, long cut, CancellationTokenSource stop, Action<int> record)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // Interrupt on the next read so the last successful write survives disposal.
            if (Position == cut && cut < Length)
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }

            var count = await base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, cut - Position)], cancellationToken)
                .ConfigureAwait(false);
            record(count);
            return count;
        }
    }
}
