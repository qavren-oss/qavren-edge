using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Hosting;
using Qavren.Edge.Sqlite;
using Qavren.Edge.VectorData;

namespace Qavren.Edge.Ingestion.Internal;

internal sealed class IngestionCollectionGuard(IServiceProvider services, IngestionRegistry registry)
    : IEdgeVectorCollectionGuard
{
    public async ValueTask<bool> ValidateAsync(IEdgeDatabase database, EdgeVectorSchema schema, string distanceFunction,
        IEmbeddingGenerator? generator, bool writing, CancellationToken cancellationToken)
    {
        // SQLite treats identifiers case-insensitively. Do not let a differently cased handle bypass the check.
        var registration = registry.All.FirstOrDefault(r =>
            string.Equals(r.CollectionName, schema.CollectionName, StringComparison.OrdinalIgnoreCase));
        if (registration is null)
        {
            return true;
        }

        await services.GetRequiredService<IEdgeHost>().EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var options = registration.Options;
        var expectedDatabase = services.GetRequiredKeyedService<IEdgeDatabase>(options.DatabaseName);
        if (!ReferenceEquals(database, expectedDatabase))
        {
            return true;
        }

        if (schema.DataTable != registration.DataTable || schema.VectorTable != registration.VectorTable
            || schema.Dimensions != (options.Dimensions ?? options.Model.Dimensions)
            || distanceFunction != options.DistanceFunction)
        {
            throw IngestionStateStore.Incompatible();
        }

        if (generator is not null)
        {
            var document = IngestionServiceResolution.FindGenerator(services, options.StoreName)
                ?? throw IngestionServiceResolution.GeneratorMissing(options.StoreName);
            var expected = writing ? document :
                document.GetService(typeof(IEmbeddingGenerator), EdgeVectorData.QueryGeneratorServiceKey)
                    as IEmbeddingGenerator ?? document;
            if (!ReferenceEquals(generator, expected))
            {
                throw IngestionStateStore.Incompatible();
            }
        }

        var state = new IngestionStateStore(database, options.StateTablePrefix);
        if (await state.CanSearchAsync(registration, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (writing)
        {
            // A MEDI writer can be the first writer, without an ingestion run row.
            if (generator is null)
            {
                throw IngestionStateStore.Incompatible();
            }

            await state.ClaimAsync(registration, cancellationToken).ConfigureAwait(false);
            return true;
        }

        // An unclaimed collection is empty in this snapshot. Never race its first writer.
        if (generator is not null && registration.EnsureModelAsync is { } ensureModel)
        {
            await ensureModel(cancellationToken).ConfigureAwait(false);
        }

        return false;
    }
}
