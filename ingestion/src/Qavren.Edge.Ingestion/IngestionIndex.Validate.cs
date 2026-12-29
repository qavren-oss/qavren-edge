using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.Ingestion;

public sealed partial class IngestionIndex
{
    private static async Task ValidateAsync(Session session, IngestionRegistration target, IndexRebuild request,
        Inventory inventory, CancellationToken ct)
    {
        var name = target.CollectionName;
        var counts = await session.State.CountAsync(name, [], ct).ConfigureAwait(false);
        if (counts.Documents != inventory.Documents.Count || counts.Failed != 0 || counts.Stale != 0)
        {
            throw Refuse("Staged document counts, failures or stale checkpoints prevent publication.");
        }

        if (!await session.State.CanSearchAsync(target, ct).ConfigureAwait(false))
        {
            throw IngestionStateStore.Incompatible();
        }

        long expected = 0;
        var matched = 0;
        foreach (var source in inventory.Plan.SourceIds)
        {
            var documents = await session.State.ListDocumentsAsync(name, source, ct).ConfigureAwait(false);
            foreach (var doc in documents)
            {
                if (!inventory.Documents.TryGetValue((source, doc.DocumentId), out var item)
                    || item.Content != doc.ContentHash || item.Recipe != doc.RecipeHash
                    || (doc.Status != IngestionDocumentStatus.Indexed
                        && (doc.Status is not (IngestionDocumentStatus.NoTextLayer or IngestionDocumentStatus.Unsupported)
                            || doc.ChunkCount != 0)))
                {
                    throw Refuse("A staged document does not match the source snapshot.");
                }

                var chunks = await ChunkDiff.ReadStoredAsync(session.Database, name, source, doc.DocumentId, false, ct)
                    .ConfigureAwait(false);
                if (chunks.Count != doc.ChunkCount)
                {
                    throw Refuse("A staged document has an incomplete chunk set.");
                }

                var duplicates = new Dictionary<ContentHash, int>();
                for (var ordinal = 0; ordinal < chunks.Count; ordinal++)
                {
                    var chunk = chunks[ordinal];
                    duplicates.TryGetValue(chunk.ContentHash, out var duplicate);
                    duplicates[chunk.ContentHash] = duplicate + 1;
                    if (chunk.Ordinal != ordinal || chunk.Key != ChunkDiff.Key(
                        ContentHash.OfText(source), ContentHash.OfText(doc.DocumentId), chunk.ContentHash, duplicate))
                    {
                        throw Refuse("A staged chunk has an unexpected key or ordinal.");
                    }
                }

                matched++;
                expected += chunks.Count;
            }
        }

        if (matched != inventory.Documents.Count)
        {
            throw Refuse("The staged source inventory is incomplete.");
        }

        var schema = session.Schema(target);
        using var db = await session.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (await db.ScalarAsync<long>($"""
            SELECT (SELECT count(*) FROM "{name}")=$expected
               AND (SELECT count(*) FROM "{schema.VectorTable}")=$expected
               AND (SELECT count(*) FROM "{name}" d JOIN "{schema.VectorTable}" v
                    ON d."{schema.RowIdColumn}"=v.rowid WHERE length(v.embedding)=$bytes)=$expected
            """, [new("$expected", expected), new("$bytes", schema.Dimensions * sizeof(float))], ct)
            .ConfigureAwait(false) != 1)
        {
            throw Refuse("The staged vectors and chunks do not match.");
        }

        if (schema.FullTextTable is { } fts)
        {
            await db.ExecuteAsync($"""INSERT INTO "{fts}"("{fts}",rank) VALUES('integrity-check',1)""",
                cancellationToken: ct).ConfigureAwait(false);
        }

        if (expected > 0 && request.Probes.Count == 0)
        {
            throw Refuse("Supply a known query hit to validate nonempty data.");
        }

        using var collection = session.Collection(target);
        foreach (var probe in request.Probes)
        {
            var found = false;
            await foreach (var hit in collection.SearchAsync(probe.Query, 10, cancellationToken: ct).ConfigureAwait(false))
            {
                var chunk = IngestedChunk.FromRecord(hit.Record);
                found |= chunk.SourceId == probe.SourceId && chunk.DocumentId == probe.DocumentId;
            }

            if (!found)
            {
                throw Refuse("A required validation query missed the expected document.");
            }
        }
    }
}
