using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Ingestion.Internal;

namespace Qavren.Edge.Ingestion.Onnx.Internal;

/// <summary>
/// What one <c>AddOnnxIngestion</c> call left behind: the registration it binds to, and - once
/// resolved - the tokenizer. Registered as an instance, so the idempotence scan is a walk of the
/// collection rather than a resolve, and shared by the <see cref="IChunkTokenizer"/> factory and
/// <see cref="OnnxIngestionStartupTask"/> so both hand back the same instance.
/// </summary>
internal sealed class OnnxIngestionBinding(string? embeddingsName)
{
    private readonly Lock _gate = new();
    private EdgeChunkTokenizer? _tokenizer;

    /// <summary>The keyed <c>AddOnnxEmbeddings</c> registration, or null for the unkeyed one.</summary>
    public string? EmbeddingsName => embeddingsName;

    /// <summary>The tokenizer once built, or null.</summary>
    public EdgeChunkTokenizer? Tokenizer
    {
        get
        {
            lock (_gate)
            {
                return _tokenizer;
            }
        }
    }

    // DI factories cannot await model I/O. Only wrap a tokenizer that is already available.
    public EdgeChunkTokenizer Resolve(IServiceProvider services)
    {
        if (Tokenizer is { } built)
        {
            return built;
        }

        var generator = IngestionServiceResolution.FindGenerator(services, embeddingsName)
            ?? throw IngestionServiceResolution.GeneratorMissing(embeddingsName);
        var preset = ResolvePreset(generator);
        ApplyToRegistrations(services, preset);
        if (generator.GetService(typeof(IEdgeTokenizer)) is not IEdgeTokenizer edge)
        {
            throw new EdgeIngestionException(EdgeErrorCode.TokenCounterMissing,
                "Await GetRecipeAsync after provisioning before resolving the chunk tokenizer.");
        }

        return Cache(edge, preset);
    }

    /// <summary>Resolves the generator, applies its preset to the matching registrations, builds the tokenizer.</summary>
    public async ValueTask<EdgeChunkTokenizer> ResolveAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (Tokenizer is { } built)
        {
            return built;
        }

        var generator = IngestionServiceResolution.FindGenerator(services, embeddingsName)
            ?? throw IngestionServiceResolution.GeneratorMissing(embeddingsName);
        var preset = ResolvePreset(generator);

        ApplyToRegistrations(services, preset);

        // THIS generator's tokenizer when it has one (built by a warm-up or a first embed), else
        // SP2's provider - which resolves the local vocabulary and caches the build per preset.
        var edge = generator.GetService(typeof(IEdgeTokenizer)) as IEdgeTokenizer;
        if (edge is null)
        {
            var provider = services.GetService<IEdgeTokenizerProvider>()
                ?? throw NotOnnx("no IEdgeTokenizerProvider is registered");
            edge = await provider.GetAsync(preset, cancellationToken).ConfigureAwait(false);
        }

        return Cache(edge, preset);
    }

    private EdgeChunkTokenizer Cache(IEdgeTokenizer edge, EmbeddingPreset preset)
    {
        lock (_gate)
        {
            return _tokenizer ??= new EdgeChunkTokenizer(edge, preset.LowerCase);
        }
    }

    /// <summary>Spec 11.2's projection, applied to every registration bound to this generator.</summary>
    public void ApplyToRegistrations(IServiceProvider services, EmbeddingPreset preset)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(preset);

        var registry = services.GetService<IngestionRegistry>();
        if (registry is null)
        {
            return;
        }

        foreach (var registration in registry.All)
        {
            if (string.Equals(registration.Options.StoreName, embeddingsName, StringComparison.Ordinal))
            {
                OnnxIngestionBuilderExtensions.ApplyPreset(registration.Options, preset);
            }
        }
    }

    public EmbeddingPreset ResolvePreset(IEmbeddingGenerator<string, Embedding<float>> generator) =>
        generator.GetService(typeof(EmbeddingPreset)) as EmbeddingPreset
            ?? throw NotOnnx("the registered generator publishes no EmbeddingPreset");

    private EdgeConfigurationException NotOnnx(string because) =>
        new(
            EdgeErrorCode.IngestionOptionsInvalid,
            $"AddOnnxIngestion({(embeddingsName is null ? string.Empty : "\"" + embeddingsName + "\"")}) needs " +
            $"the generator AddOnnxEmbeddings registers, but {because}. Call AddOnnxEmbeddings() under the same " +
            "name, or supply a tokenizer with UseChunkTokenizer() and a throttle with UseIngestionThrottle().");
}
