using Microsoft.Extensions.AI;
using Qavren.Edge.Embeddings.Onnx;

namespace Qavren.Edge.Ingestion.Tests.Tier3;

/// <summary>Study only. The actual graph still pools and layer-normalizes all 768 coordinates.</summary>
internal sealed class NomicStudyGenerator(IEmbeddingGenerator<string, Embedding<float>> inner)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    private NomicStudyGenerator? _query;

    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        var service = base.GetService(serviceType, serviceKey);
        return service switch
        {
            EmbeddingPreset preset =>
                preset with { Dimensions = 512, Normalize = true },
            EmbeddingGeneratorMetadata meta => new EmbeddingGeneratorMetadata(
                meta.ProviderName, meta.ProviderUri, meta.DefaultModelId, 512),
            IEmbeddingGenerator<string, Embedding<float>> query when serviceKey is EdgeEmbeddings.QueryServiceKey =>
                LazyInitializer.EnsureInitialized(ref _query, () => new NomicStudyGenerator(query)),
            _ => service,
        };
    }

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Dimensions is not (null or 512))
        {
            throw new InvalidOperationException("Unexpected study dimensions.");
        }

        var full = await base.GenerateAsync(values, options is null ? null : new() { ModelId = options.ModelId },
            cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < full.Count; i++)
        {
            if (full[i].Vector.Length != 768)
            {
                throw new InvalidOperationException("The Nomic study requires the full 768-wide graph output.");
            }

            var prefix = full[i].Vector[..512].ToArray();
            EmbeddingPooler.L2Normalize(prefix);
            full[i] = new Embedding<float>(prefix) { ModelId = full[i].ModelId };
        }

        return full;
    }
}
