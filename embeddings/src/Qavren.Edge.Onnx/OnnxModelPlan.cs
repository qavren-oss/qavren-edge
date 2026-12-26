namespace Qavren.Edge.Onnx;

/// <summary>
/// A model root that can be inspected without creating directories. Implement this alongside
/// <see cref="IEdgeModelPaths"/> when a custom path implementation is used with
/// <see cref="IOnnxModelProvisioningStore.Plan(OnnxModelManifest)"/>.
/// </summary>
public interface IOnnxModelPathPreview
{
    /// <summary>The path that <see cref="IEdgeModelPaths.Models"/> would create.</summary>
    string ModelsPath { get; }
}

/// <summary>A read-only estimate. Existing unverified bytes may still need replacement.</summary>
/// <param name="Manifest">Snapshot of the identity, license and expected files.</param>
/// <param name="IsProvisioned">The marker and all file lengths match.</param>
/// <param name="UnverifiedBytes">Complete bytes without a matching marker.</param>
/// <param name="PartialBytes">Bytes in resumable staging files.</param>
/// <param name="FreeDiskBytes">Available space, or null when unknown.</param>
/// <param name="FreeDiskMarginBytes">Headroom required in addition to the estimated transfer.</param>
public sealed record OnnxModelPlan(
    OnnxModelManifest Manifest,
    bool IsProvisioned,
    long UnverifiedBytes,
    long PartialBytes,
    long? FreeDiskBytes,
    long FreeDiskMarginBytes)
{
    /// <summary>Total declared bytes.</summary>
    public long TotalBytes => Manifest.TotalSizeBytes;

    /// <summary>Estimated transfer if existing bytes verify and the server honors resume.</summary>
    public long BytesToTransfer => IsProvisioned ? 0 : TotalBytes - UnverifiedBytes - PartialBytes;

    /// <summary>Unknown space permits an attempt. The transfer still checks each file.</summary>
    public bool FitsOnDisk => IsProvisioned || FreeDiskBytes is not { } free || free - FreeDiskMarginBytes >= BytesToTransfer;

    internal static bool Matches(OnnxModelManifest left, OnnxModelManifest right) =>
        left with { Files = right.Files } == right && left.Files.SequenceEqual(right.Files);
}

/// <summary>Optional store capability for explicit, manifest-specific approval.</summary>
public interface IOnnxModelProvisioningStore : IOnnxModelStore
{
    /// <summary>Inspect local state without creating, verifying or downloading files.</summary>
    /// <param name="manifest">The registered manifest.</param>
    /// <returns>A snapshot for the approval screen.</returns>
    /// <exception cref="NotSupportedException">
    /// The configured <see cref="IEdgeModelPaths"/> does not implement <see cref="IOnnxModelPathPreview"/>.
    /// </exception>
    OnnxModelPlan Plan(OnnxModelManifest manifest);

    /// <summary>Recheck approval, policy and space under the model gate before transfer.</summary>
    /// <param name="manifest">The current registration.</param>
    /// <param name="approved">The plan approved by the application.</param>
    /// <param name="progress">Optional transfer progress.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The verified model.</returns>
    ValueTask<ProvisionedModel> ProvisionAsync(
        OnnxModelManifest manifest, OnnxModelPlan approved,
        IProgress<ModelProvisioningProgress>? progress = null, CancellationToken cancellationToken = default);
}
