using Qavren.Edge.Onnx;

namespace Qavren.Edge.Embeddings.Onnx;

/// <summary>Explicit provisioning for one embedding registration, resolved with the generator's DI key.</summary>
public interface IEmbeddingModelProvisioner
{
    /// <summary>Inspect the registered manifest and local files without downloading or loading a model.</summary>
    /// <returns>A snapshot for the application to present before approval.</returns>
    OnnxModelPlan Plan();

    /// <summary>Materialize the approved manifest. A changed revision requires a new plan.</summary>
    /// <param name="approved">The plan the application approved.</param>
    /// <param name="progress">Optional per-file progress.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The verified local model.</returns>
    ValueTask<ProvisionedModel> ProvisionAsync(OnnxModelPlan approved,
        IProgress<ModelProvisioningProgress>? progress = null, CancellationToken cancellationToken = default);
}

internal sealed class EmbeddingModelProvisioner(IOnnxModelStore store, OnnxModelManifest manifest)
    : IEmbeddingModelProvisioner
{
    private IOnnxModelProvisioningStore Store => store as IOnnxModelProvisioningStore
        ?? throw new EdgeModelProvisioningException(EdgeErrorCode.ModelNotProvisioned,
            manifest.ModelId, manifest.GraphFile, "The configured store does not support explicit provisioning plans.");

    public OnnxModelPlan Plan() => Store.Plan(manifest);

    public ValueTask<ProvisionedModel> ProvisionAsync(OnnxModelPlan approved,
        IProgress<ModelProvisioningProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Store.ProvisionAsync(manifest, approved, progress, cancellationToken);
}
