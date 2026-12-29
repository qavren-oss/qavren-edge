using Microsoft.Extensions.AI;
using Qavren.Edge.VectorData;

namespace Qavren.Edge.Ingestion;

/// <summary>A keyed, app-owned model binding. The availability check must verify local assets without downloading.</summary>
public sealed record IndexProfile(
    ChunkModelProfile Model,
    Func<CancellationToken, ValueTask<IChunkTokenizer>> ResolveTokenizerAsync,
    IEmbeddingGenerator<string, Embedding<float>> Generator,
    Func<CancellationToken, ValueTask<bool>> IsAvailableAsync)
{
    /// <summary>Bind a tokenizer that does not need asynchronous initialization.</summary>
    public IndexProfile(ChunkModelProfile model, IChunkTokenizer tokenizer,
        IEmbeddingGenerator<string, Embedding<float>> generator, Func<CancellationToken, ValueTask<bool>> isAvailableAsync)
        : this(model, _ => ValueTask.FromResult(tokenizer), generator, isAvailableAsync)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);
    }
}

/// <summary>A query whose top results must include the given document before publication.</summary>
public sealed record IndexProbe(string Query, string SourceId, string DocumentId);

/// <summary>A complete, stable, re-openable source snapshot and the keyed profile to build with.</summary>
public sealed record IndexRebuild(string Profile, IReadOnlyList<IngestionSource> Sources, IReadOnlyList<IndexProbe> Probes)
{
    /// <summary>Previously indexed documents intentionally absent from this snapshot.</summary>
    public IReadOnlyList<(string SourceId, string DocumentId)> Removed { get; init; } = [];

    /// <summary>Reports durable source checkpoints and entry into validation. Await the operation for publication.</summary>
    public IProgress<IndexGeneration>? Progress { get; init; }

    /// <summary>Additional free storage to leave untouched, in bytes.</summary>
    public long ReserveBytes { get; init; }
}

/// <summary>Preflight estimates. Compressed inputs may expand beyond the estimate.</summary>
public sealed record IndexPlan(
    IReadOnlyList<string> SourceIds, int DocumentCount, string TargetIdentity, bool ModelAvailable,
    long VectorBytes, long TextBytes, long IndexBytes, long WalBytes, long FreeBytes, bool Ready);

/// <summary>A durable generation. CompletedSources counts fully committed source runs.</summary>
public sealed record IndexGeneration(
    string Id, string PhysicalName, string? Profile, string State, string? Predecessor, int CompletedSources);

/// <summary>Keep this read lease until enumeration finishes. Never mutate the physical collection directly.</summary>
public sealed class IndexSnapshot : IDisposable
{
    private readonly FileStream? _lease;

    internal IndexSnapshot(IndexGeneration generation, EdgeDynamicVectorStoreCollection collection, FileStream? lease)
    {
        Generation = generation;
        Collection = collection;
        _lease = lease;
    }

    /// <summary>The generation selected once for this read.</summary>
    public IndexGeneration Generation { get; }

    /// <summary>The matching schema and query generator.</summary>
    public EdgeDynamicVectorStoreCollection Collection { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            Collection.Dispose();
        }
        finally
        {
            _lease?.Dispose();
        }
    }
}
