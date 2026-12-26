using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Qavren.Edge.Onnx.Internal;

/// <summary>
/// The on-disk layout every model source writes into, and the marker every source's output is
/// described by. This half lives beside the store rather than in its own file because the store is
/// the only writer of the marker and the sources are the only writers of the files - splitting the
/// two halves of one invariant across two files is how they drift. The path rules themselves are in
/// <c>OnnxModelLayout.Paths.cs</c>, which the chat package compiles too.
/// </summary>
internal static partial class OnnxModelLayout
{
    /// <summary>The provisioning marker's filename.</summary>
    public const string MarkerFileName = ".qavren-model.json";

    /// <summary>Whether every file exists at exactly its declared length.</summary>
    /// <param name="directory">The model directory.</param>
    /// <param name="manifest">The manifest.</param>
    /// <returns>True when every length matches.</returns>
    public static bool LengthsMatch(string directory, OnnxModelManifest manifest)
    {
        foreach (var file in manifest.Files)
        {
            var info = new FileInfo(FilePath(directory, file.RelativePath));
            if (!info.Exists || info.Length != file.SizeBytes)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Manifest-relative path to absolute path, for every file.</summary>
    /// <param name="directory">The model directory.</param>
    /// <param name="manifest">The manifest.</param>
    /// <returns>The resolved map.</returns>
    public static Dictionary<string, string> Resolve(string directory, OnnxModelManifest manifest)
    {
        var resolved = new Dictionary<string, string>(manifest.Files.Count, StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            resolved[file.RelativePath] = FilePath(directory, file.RelativePath);
        }

        return resolved;
    }

    /// <summary>
    /// Hashes the file on disk and compares it to the manifest. The digest is always taken from
    /// the completed file, never from an in-flight buffer, and a file that fails is deleted before
    /// the exception leaves: wrong bytes left at a path the layout owns are one stale marker away
    /// from being trusted by the length-only fast path.
    /// </summary>
    /// <param name="path">
    /// The absolute path to verify. Always a path inside the model directory - a staging file or a
    /// destination - and never a consumer's own copy, because a mismatch deletes it.
    /// </param>
    /// <param name="file">The manifest entry.</param>
    /// <param name="modelId">The model id, for the exception.</param>
    /// <param name="sourceUri">Where the bytes came from, when they came from somewhere.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The lowercase-hex digest.</returns>
    public static async Task<string> VerifyAsync(
        string path,
        OnnxModelFile file,
        string modelId,
        Uri? sourceUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);

        var actual = await HashAsync(path, cancellationToken).ConfigureAwait(false);
        if (string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return actual;
        }

        var length = new FileInfo(path).Length;
        File.Delete(path);

        throw new EdgeModelProvisioningException(
            EdgeErrorCode.ModelHashMismatch,
            modelId,
            file.RelativePath,
            $"'{file.RelativePath}' hashes to {actual} but the manifest declares {file.Sha256}. " +
            "The file was deleted rather than used: an inference session created over the wrong bytes " +
            "produces vectors that are silently incomparable with every vector already in the store.")
        {
            ExpectedSha256 = file.Sha256,
            ActualSha256 = actual,
            ExpectedBytes = file.SizeBytes,
            ActualBytes = length,
            SourceUri = sourceUri,
        };
    }

    /// <summary>SHA-256 of a file on disk, lowercase hex.</summary>
    /// <param name="path">The absolute path.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The lowercase-hex digest.</returns>
    public static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexStringLower(digest);
        }
    }
}

/// <summary>One file, as the provisioning marker records it.</summary>
/// <param name="RelativePath">The manifest-relative path.</param>
/// <param name="Role">The file's role.</param>
/// <param name="SizeBytes">The declared size.</param>
/// <param name="Sha256">The declared digest.</param>
/// <param name="Path">The absolute path it landed at.</param>
internal sealed record ModelMarkerFile(
    string RelativePath,
    OnnxModelFileRole Role,
    long SizeBytes,
    string Sha256,
    string Path);

/// <summary>
/// <c>&lt;modelId&gt;/&lt;sha16&gt;/.qavren-model.json</c>: each file's expected size and SHA-256,
/// the resolved paths, the total bytes and the timestamp.
/// </summary>
internal sealed record ModelMarker
{
    /// <summary>The manifest's model id.</summary>
    public required string ModelId { get; init; }

    /// <summary>The manifest-relative graph path.</summary>
    public required string GraphFile { get; init; }

    /// <summary>The graph's lowercase-hex digest.</summary>
    public required string GraphSha256 { get; init; }

    /// <summary>The sum of every file's declared size.</summary>
    public required long TotalSizeBytes { get; init; }

    /// <summary>When provisioning completed.</summary>
    public required DateTimeOffset ProvisionedAtUtc { get; init; }

    /// <summary>Every file the manifest declared.</summary>
    public required IReadOnlyList<ModelMarkerFile> Files { get; init; }
}

/// <summary>
/// Source-generated, not reflection-based: this package is AOT- and trim-safe, and a
/// <c>JsonSerializer.Serialize(object)</c> call would be the one thing in it that is not.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ModelMarker))]
internal sealed partial class ModelMarkerJsonContext : JsonSerializerContext;

/// <summary>
/// Spec 6.3's store. Owns the layout, the marker, the per-model provisioning lock and the CoreML
/// cache purge; the sources own nothing but the bytes.
/// </summary>
internal sealed class OnnxModelStore : IOnnxModelProvisioningStore, IDisposable
{
    private static readonly Action<ILogger, string, string, long, Exception?> s_provisioned =
        LoggerMessage.Define<string, string, long>(
            LogLevel.Information,
            new EventId(EdgeAiEventIds.ModelProvisioned, nameof(EdgeAiEventIds.ModelProvisioned)),
            "Model {ModelId} is provisioned from {Source} ({Bytes} bytes) and verified.");

    private static readonly Action<ILogger, string, string, Exception?> s_ortCachePurged =
        LoggerMessage.Define<string, string>(
            LogLevel.Information,
            new EventId(EdgeAiEventIds.OrtCachePurged, nameof(EdgeAiEventIds.OrtCachePurged)),
            "Purged the ORT cache subtree for model {ModelId} at {Directory}.");

    private readonly HttpOnnxModelSourceOptions _http;
    internal Func<string, long?> FreeSpace { get; init; } = OnnxModelLayout.FreeSpace;
    private readonly IEdgeModelPaths _paths;
    private readonly IOnnxModelSource[] _sources;
    private readonly ILogger<OnnxModelStore> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProvisionedModel> _provisioned = new(StringComparer.Ordinal);

    /// <summary>Creates the store.</summary>
    /// <param name="paths">The model root and the ORT cache root.</param>
    /// <param name="sources">
    /// The registered sources. <c>FileOnnxModelSource</c> is ordered last whatever its registration
    /// index, because it is the fallback and <c>AddOnnx</c> - which registers it - is almost always
    /// called before the source a consumer actually wants probed first.
    /// </param>
    /// <param name="logger">The logger.</param>
    /// <param name="http">Shared download switch and disk margin.</param>
    public OnnxModelStore(
        IEdgeModelPaths paths,
        IEnumerable<IOnnxModelSource> sources,
        ILogger<OnnxModelStore> logger,
        IOptions<HttpOnnxModelSourceOptions>? http = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(logger);

        _http = http?.Value ?? new HttpOnnxModelSourceOptions();
        _paths = paths;
        _logger = logger;

        var ordered = new List<IOnnxModelSource>();
        var fallbacks = new List<IOnnxModelSource>();
        foreach (var source in sources)
        {
            (source is FileOnnxModelSource ? fallbacks : ordered).Add(source);
        }

        ordered.AddRange(fallbacks);
        _sources = [.. ordered];
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ProvisionedModelIds => [.. _provisioned.Keys];

    /// <inheritdoc />
    public ProvisionedModel? TryGet(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        return _provisioned.TryGetValue(modelId, out var model) ? model : null;
    }

    /// <inheritdoc />
    public bool IsProvisioned(OnnxModelManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        return Ready(OnnxModelLayout.DirectoryFor(_paths.Models, manifest), manifest);
    }

    private static bool Ready(string directory, OnnxModelManifest manifest)
    {
        var path = Path.Combine(directory, OnnxModelLayout.MarkerFileName);
        if (!File.Exists(path) || !OnnxModelLayout.LengthsMatch(directory, manifest))
        {
            return false;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var marker = JsonSerializer.Deserialize(stream, ModelMarkerJsonContext.Default.ModelMarker);
            return marker?.ModelId == manifest.ModelId && marker?.GraphFile == manifest.GraphFile
                && marker?.Files is { } files && files.Count == manifest.Files.Count
                && files.Select(static f => f is null ? null : new OnnxModelFile(f.RelativePath, f.Role, f.SizeBytes, f.Sha256))
                    .SequenceEqual(manifest.Files);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public OnnxModelPlan Plan(OnnxModelManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (_paths is not IOnnxModelPathPreview preview)
        {
            throw new NotSupportedException(
                $"Planning requires {_paths.GetType().Name} to implement {nameof(IOnnxModelPathPreview)}. " +
                $"Its {nameof(IEdgeModelPaths.Models)} getter creates directories and cannot be used for a read-only plan.");
        }

        var snapshot = manifest with { Files = Array.AsReadOnly(manifest.Files.ToArray()) };
        return Inspect(snapshot, preview.ModelsPath);
    }

    private OnnxModelPlan Inspect(OnnxModelManifest manifest, string root)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(_http.FreeDiskMarginBytes);
        var directory = OnnxModelLayout.DirectoryFor(root, manifest);
        var ready = Ready(directory, manifest);
        long complete = 0, partial = 0;
        if (!ready)
        {
            foreach (var file in manifest.Files)
            {
                var path = OnnxModelLayout.FilePath(directory, file.RelativePath);
                var placed = new FileInfo(path);
                var staged = new FileInfo(OnnxModelLayout.PartPath(path));
                if (placed.Exists && placed.Length == file.SizeBytes)
                {
                    complete += file.SizeBytes;
                }
                else if (staged.Exists && staged.Length <= file.SizeBytes)
                {
                    partial += staged.Length;
                }
            }
        }

        return new OnnxModelPlan(manifest, ready, complete, partial,
            FreeSpace(directory), _http.FreeDiskMarginBytes);
    }

    /// <inheritdoc />
    public ValueTask<ProvisionedModel> EnsureAsync(
        OnnxModelManifest manifest,
        IProgress<ModelProvisioningProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        ResolveAsync(manifest, false, null, progress, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ProvisionedModel> ResolveLocalAsync(OnnxModelManifest manifest, CancellationToken cancellationToken = default) =>
        ResolveAsync(manifest, true, null, null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ProvisionedModel> ProvisionAsync(
        OnnxModelManifest manifest, OnnxModelPlan approved,
        IProgress<ModelProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approved);
        return ResolveAsync(manifest, false, approved, progress, cancellationToken);
    }

    private async ValueTask<ProvisionedModel> ResolveAsync(
        OnnxModelManifest manifest, bool localOnly, OnnxModelPlan? approved,
        IProgress<ModelProvisioningProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var gate = _gates.GetOrAdd(manifest.ModelId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (approved is not null)
            {
                manifest = manifest with { Files = Array.AsReadOnly(manifest.Files.ToArray()) };
                if (!OnnxModelPlan.Matches(manifest, approved.Manifest))
                {
                    throw new EdgeModelProvisioningException(EdgeErrorCode.ModelNotProvisioned,
                        manifest.ModelId, manifest.GraphFile, "The approved manifest changed. Request a new plan.");
                }
            }

            var directory = OnnxModelLayout.DirectoryFor(_paths.Models, manifest);
            var started = Stopwatch.GetTimestamp();
            if (Ready(directory, manifest))
            {
                if (_provisioned.TryGetValue(manifest.ModelId, out var cached) && cached.Directory == directory
                    && cached.GraphSha256 == OnnxModelLayout.Graph(manifest).Sha256
                    && cached.Files.Keys.SequenceEqual(manifest.Files.Select(static f => f.RelativePath)))
                {
                    return cached;
                }

                var present = new ProvisionedModel(
                    manifest.ModelId,
                    directory,
                    OnnxModelLayout.FilePath(directory, manifest.GraphFile),
                    OnnxModelLayout.Graph(manifest).Sha256,
                    OnnxModelLayout.Resolve(directory, manifest),
                    ModelProvisioningSource.AlreadyPresent,
                    Stopwatch.GetElapsedTime(started));

                _provisioned[manifest.ModelId] = present;
                return present;
            }

            // Every path is resolved before any source writes one, so a manifest path that climbs
            // out of the model directory fails the whole manifest, not just the files listed after
            // the ones already copied.
            _ = OnnxModelLayout.Resolve(directory, manifest);

            if (approved is not null)
            {
                var current = Inspect(manifest, _paths.Models);
                if (!current.FitsOnDisk)
                {
                    throw new EdgeModelProvisioningException(EdgeErrorCode.ModelInsufficientDiskSpace,
                        manifest.ModelId, manifest.GraphFile, "Insufficient free space for the model and safety margin.")
                    {
                        ExpectedBytes = current.BytesToTransfer,
                        ActualBytes = current.FreeDiskBytes,
                    };
                }

                localOnly = !_http.AllowDownload;
            }

            var model = await ProvisionAsync(manifest, directory, localOnly, progress, cancellationToken).ConfigureAwait(false);
            PurgeStaleRevisions(manifest);
            await WriteMarkerAsync(directory, manifest, model, cancellationToken).ConfigureAwait(false);

            _provisioned[manifest.ModelId] = model;
            s_provisioned(_logger, manifest.ModelId, model.Source.ToString(), manifest.TotalSizeBytes, null);
            return model;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(string modelId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        // Resolved before anything is deleted: an id of ".." is the parent of the model root.
        var modelDirectory = OnnxModelLayout.ModelRoot(_paths.Models, modelId);
        var cacheDirectory = OnnxModelLayout.ModelRoot(_paths.OrtCache, modelId);

        // The gate EnsureAsync holds. Without it a removal pulls the directory out from under a
        // download in flight: an IOException on Windows, and on Unix a transfer that completes
        // into an unlinked tree and then writes a marker for nothing.
        var gate = _gates.GetOrAdd(modelId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(modelDirectory))
            {
                Directory.Delete(modelDirectory, recursive: true);
            }

            // The CoreML cache is keyed on <modelId>/<sha16>, and a cache entry that outlives its
            // model is a compile ORT will never be asked for again.
            if (Directory.Exists(cacheDirectory))
            {
                Directory.Delete(cacheDirectory, recursive: true);
                s_ortCachePurged(_logger, modelId, cacheDirectory, null);
            }

            _provisioned.TryRemove(modelId, out _);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }

        _gates.Clear();
    }

    private static EdgeModelProvisioningException Missing(OnnxModelManifest manifest) =>
        new(EdgeErrorCode.ModelNotProvisioned, manifest.ModelId, manifest.GraphFile,
            "Model unavailable locally. Approve a provisioning plan or supply verified local files.");

    private async ValueTask<ProvisionedModel> ProvisionAsync(
        OnnxModelManifest manifest,
        string directory,
        bool localOnly,
        IProgress<ModelProvisioningProgress>? progress,
        CancellationToken cancellationToken)
    {
        EdgeModelProvisioningException? first = null;
        foreach (var source in _sources)
        {
            if ((localOnly && source is not ILocalOnnxModelSource) || !source.CanProvide(manifest))
            {
                continue;
            }

            if (first is null)
            {
                // Invalidate the old claim only when a source is about to write.
                _provisioned.TryRemove(manifest.ModelId, out _);
                Directory.CreateDirectory(directory);
                File.Delete(Path.Combine(directory, OnnxModelLayout.MarkerFileName));
            }

            try
            {
                return await source.EnsureAsync(manifest, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (EdgeModelProvisioningException ex)
            {
                // Keep probing: a bundled asset that is absent from this flavour of the app is not
                // a reason to skip the download source registered after it. The FIRST failure is
                // what surfaces, because it is the one the consumer's own ordering says matters.
                first ??= ex;
            }
        }

        throw first ?? Missing(manifest);
    }

    private void PurgeStaleRevisions(OnnxModelManifest manifest)
    {
        var keep = OnnxModelLayout.Sha16(manifest);

        PurgeSiblings(OnnxModelLayout.ModelRoot(_paths.Models, manifest.ModelId), keep, cache: false, manifest.ModelId);
        PurgeSiblings(OnnxModelLayout.ModelRoot(_paths.OrtCache, manifest.ModelId), keep, cache: true, manifest.ModelId);
    }

    private void PurgeSiblings(string parent, string keep, bool cache, string modelId)
    {
        if (!Directory.Exists(parent))
        {
            return;
        }

        foreach (var stale in Directory.EnumerateDirectories(parent))
        {
            var name = Path.GetFileName(stale);
            if (string.Equals(name, keep, StringComparison.Ordinal) || !IsRevisionDirectory(name))
            {
                continue;
            }

            Directory.Delete(stale, recursive: true);
            if (cache)
            {
                s_ortCachePurged(_logger, modelId, stale, null);
            }
        }
    }

    /// <summary>
    /// Whether a directory under <c>&lt;modelId&gt;/</c> is one the layout made: sixteen hex
    /// characters of a graph digest. <c>&lt;modelId&gt;/</c> is also where the file source looks for
    /// files a consumer staged by hand, and a manifest whose graph lives in <c>onnx/</c> stages an
    /// <c>onnx</c> directory there - which is somebody's model, not a stale revision.
    /// </summary>
    private static bool IsRevisionDirectory(string name)
    {
        if (name.Length != 16)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task WriteMarkerAsync(
        string directory,
        OnnxModelManifest manifest,
        ProvisionedModel model,
        CancellationToken cancellationToken)
    {
        var files = new List<ModelMarkerFile>(manifest.Files.Count);
        foreach (var file in manifest.Files)
        {
            files.Add(new ModelMarkerFile(
                file.RelativePath,
                file.Role,
                file.SizeBytes,
                file.Sha256,
                OnnxModelLayout.FilePath(directory, file.RelativePath)));
        }

        var marker = new ModelMarker
        {
            ModelId = manifest.ModelId,
            GraphFile = manifest.GraphFile,
            GraphSha256 = model.GraphSha256,
            TotalSizeBytes = manifest.TotalSizeBytes,
            ProvisionedAtUtc = DateTimeOffset.UtcNow,
            Files = files,
        };

        var path = Path.Combine(directory, OnnxModelLayout.MarkerFileName);
        var staging = OnnxModelLayout.PartPath(path);
        try
        {
            var stream = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(
                    stream, marker, ModelMarkerJsonContext.Default.ModelMarker, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
