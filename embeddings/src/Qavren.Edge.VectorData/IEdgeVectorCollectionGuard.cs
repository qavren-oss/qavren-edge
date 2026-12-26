using Microsoft.Extensions.AI;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.VectorData;

/// <summary>Validates a DI-managed collection before query embedding or upsert.</summary>
public interface IEdgeVectorCollectionGuard
{
    /// <summary>Checks the effective schema and generator before using the vector space.</summary>
    /// <param name="database">The store's actual database.</param>
    /// <param name="schema">The physical collection being opened.</param>
    /// <param name="distanceFunction">The requested metric.</param>
    /// <param name="generator">The selected generator, or null for supplied vectors.</param>
    /// <param name="writing">True for an upsert.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>False for a search of an empty, uninitialized collection. Incompatible operations throw.</returns>
    ValueTask<bool> ValidateAsync(IEdgeDatabase database, EdgeVectorSchema schema, string distanceFunction,
        IEmbeddingGenerator? generator, bool writing, CancellationToken cancellationToken);
}
