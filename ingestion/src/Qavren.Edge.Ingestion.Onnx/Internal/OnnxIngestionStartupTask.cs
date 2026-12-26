using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Onnx;

namespace Qavren.Edge.Ingestion.Onnx.Internal;

/// <summary>
/// Order 390 projects the preset and prepares the local tokenizer when available.
/// Otherwise the pipeline retries asynchronously after explicit provisioning.
/// </summary>
/// <remarks>
/// Takes the <see cref="IServiceProvider"/> rather than the generator for the same reason every
/// SP2 startup task does: <c>EdgeHost</c>'s constructor eagerly resolves every startup task, and
/// resolving the generator here would drag <c>IEdgeHost</c> into its own construction path.
/// Silent when nothing is bound - no <c>AddIngestion</c> registration names this generator, or no
/// generator is registered at all - because the core's order-400 task reports both conditions
/// itself (6001 / 6208) and a second report would name the wrong call.
/// </remarks>
internal sealed class OnnxIngestionStartupTask(IServiceProvider services, OnnxIngestionBinding binding, bool useBinding = true)
    : IEdgeStartupTask
{
    /// <summary>Ten before the core's validate task, and after every SP2 order (200-300).</summary>
    public const int PreValidate = EdgeIngestionStartupOrder.Validate - 10;

    /// <inheritdoc />
    public int Order => PreValidate;

    /// <summary>The binding this task warms.</summary>
    public OnnxIngestionBinding Binding => binding;

    /// <inheritdoc />
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var registry = services.GetService<IngestionRegistry>();
        if (registry is null)
        {
            return;
        }

        var matching = registry.All.Where(r =>
            string.Equals(r.Options.StoreName, binding.EmbeddingsName, StringComparison.Ordinal)).ToArray();
        if (matching.Length == 0 ||
            IngestionServiceResolution.FindGenerator(services, binding.EmbeddingsName) is not { } generator)
        {
            return;
        }

        var preset = binding.ResolvePreset(generator);
        binding.ApplyToRegistrations(services, preset);
        if (generator.GetService(typeof(OnnxEmbeddingGenerator)) is OnnxEmbeddingGenerator onnx)
        {
            if (preset.DocumentPrefix != preset.QueryPrefix && ReferenceEquals(onnx, onnx.AsQueryGenerator()))
            {
                throw new EdgeConfigurationException(EdgeErrorCode.IngestionOptionsInvalid,
                    "Ingestion requires EmbeddingInputKind.Document when document and query prefixes differ.");
            }

            var store = services.GetRequiredService<IOnnxModelStore>();
            async ValueTask EnsureModelAsync(CancellationToken ct) =>
                await store.ResolveLocalAsync(preset.Manifest, ct).ConfigureAwait(false);

            foreach (var registration in matching)
            {
                registration.EnsureModelAsync = EnsureModelAsync;
            }
        }

        if (!useBinding)
        {
            return;
        }

        foreach (var registration in matching)
        {
            registration.ResolveTokenizerAsync = async ct =>
                await binding.ResolveAsync(services, ct).ConfigureAwait(false);
        }

        try
        {
            await binding.ResolveAsync(services, cancellationToken).ConfigureAwait(false);
        }
        catch (EdgeException ex) when (ex.Code is EdgeErrorCode.ModelNotProvisioned or EdgeErrorCode.ModelAssetMissing)
        {
            // Ordinary startup must leave SQLite usable before consent.
            return;
        }

        foreach (var registration in matching)
        {
            registration.Tokenizer = binding.Tokenizer;
        }
    }
}
