using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Sqlite;
using Qavren.Edge.VectorData;

namespace Qavren.Edge.Ingestion;

public sealed partial class IngestionIndex
{
    private static Task<IndexGeneration> PublishAsync(Session session, IndexGeneration active,
        IndexGeneration next, CancellationToken ct) =>
        session.Database.ExecuteInTransactionAsync(async (db, _, token) =>
        {
            var rollback = next.State == "Retired";
            if (rollback ? active.Predecessor != next.Id : next.Predecessor != active.Id)
            {
                throw IngestionStateStore.Incompatible();
            }

            RequireOne(await db.ExecuteAsync($"""
                UPDATE "{session.Table}" SET state='Retired', predecessor=NULL
                WHERE logical=$name AND id=$id AND state='Active' AND predecessor IS $previous
                """, [new("$name", session.Name), new("$id", active.Id),
                new("$previous", (object?)active.Predecessor ?? DBNull.Value)], token).ConfigureAwait(false));
            var previous = rollback ? null : active.Id;
            RequireOne(await db.ExecuteAsync($"""
                UPDATE "{session.Table}" SET state='Active', predecessor=$previous
                WHERE logical=$name AND id=$id AND state=$state AND predecessor IS $expected
                  AND (id='original' OR identity=(
                    SELECT value FROM "{session.State.MetaTable}" WHERE key=$marker))
                """, [new("$name", session.Name), new("$id", next.Id), new("$state", next.State),
                new("$marker", IngestionStateStore.IdentityKey(next.PhysicalName)),
                new("$previous", (object?)previous ?? DBNull.Value),
                new("$expected", (object?)next.Predecessor ?? DBNull.Value)], token).ConfigureAwait(false));
            token.ThrowIfCancellationRequested();
            return next with { State = "Active", Predecessor = previous };
        }, ct);

    /// <summary>Restore the previous generation before any intervening incremental write.</summary>
    public async Task<IndexGeneration> RollbackAsync(string expectedActiveId, string? collectionName = null,
        CancellationToken cancellationToken = default)
    {
        var session = await StartAsync(collectionName, cancellationToken).ConfigureAwait(false);
        using var writer = session.Writer();
        var rows = await session.RowsAsync(cancellationToken).ConfigureAwait(false);
        if (Session.Pending(rows) is not null)
        {
            throw Busy();
        }

        var active = Session.Active(rows).Generation;
        var previous = rows.SingleOrDefault(x => x.Generation.Id == active.Predecessor);
        if (active.Id != expectedActiveId || previous?.Generation.State != "Retired")
        {
            throw Refuse("Rollback is unavailable. Rebuild from the current sources.");
        }

        var registration = await session.ResolveAsync(previous, cancellationToken).ConfigureAwait(false);
        if (registration.EnsureModelAsync is { } ensure)
        {
            await ensure(cancellationToken).ConfigureAwait(false);
        }

        return await PublishAsync(session, active, previous.Generation, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Exclusively discard an unreferenced generated collection. Never deletes original tables or models.</summary>
    public async Task DiscardAsync(string generationId, string? collectionName = null,
        CancellationToken cancellationToken = default)
    {
        var session = await StartAsync(collectionName, cancellationToken).ConfigureAwait(false);
        using var writer = session.Writer();
        using var exclusive = session.Maintenance();
        var physical = "qgi_" + generationId;
        if (!Guid.TryParseExact(generationId, "N", out _))
        {
            throw Refuse("Only generated indexes can be discarded.");
        }

        await session.Database.ExecuteInTransactionAsync(async (db, _, ct) =>
        {
            var owner = await db.ScalarAsync<string>($"""
                DELETE FROM "{session.Table}"
                WHERE logical=$name AND id=$id AND physical=$physical COLLATE BINARY AND state!='Active'
                  AND NOT EXISTS(SELECT 1 FROM "{session.Table}" WHERE logical=$name AND predecessor=$id)
                RETURNING has_fts
                """, [new("$name", session.Name), new("$id", generationId), new("$physical", physical)], ct)
                .ConfigureAwait(false);
            if (owner is not ("0" or "1"))
            {
                throw IngestionStateStore.Incompatible();
            }

            // Generated names use the default sidecar formats. Cleanup needs no model or tokenizer.
            var definition = IngestionSchema.BuildDefinition(1, Microsoft.Extensions.VectorData.DistanceFunction.CosineDistance, owner == "1");
            using var store = new EdgeVectorStore(session.Database);
            using var collection = store.GetDynamicCollection(physical, definition);
            var schema = (EdgeVectorSchema)collection.GetService(typeof(EdgeVectorSchema))!;
            foreach (var sql in schema.BuildDropSql())
            {
                await db.ExecuteAsync(sql, cancellationToken: ct).ConfigureAwait(false);
            }

            var state = session.State;
            await db.ExecuteAsync($"""
                DELETE FROM "{state.DocumentTable}" WHERE collection=$physical;
                DELETE FROM "{state.RunTable}" WHERE collection=$physical;
                DELETE FROM "{state.MetaTable}" WHERE key=$marker;
                """, [new("$physical", physical), new("$marker", IngestionStateStore.IdentityKey(physical))], ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }
}
