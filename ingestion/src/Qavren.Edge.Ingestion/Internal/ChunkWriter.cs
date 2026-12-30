using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Qavren.Edge.Sqlite;
using static Qavren.Edge.VectorData.Internal.SqliteTransactionCommands;
using MEVD = Microsoft.Extensions.VectorData;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>The per-document facts every written row carries.</summary>
/// <param name="SourceId">The source.</param>
/// <param name="DocumentId">The document.</param>
/// <param name="ExtractorId">The extractor that produced it.</param>
/// <param name="MediaType">Its media type.</param>
/// <param name="CreatedUtc">The run's clock, so one run stamps one value.</param>
/// <param name="Metadata">The document's selected metadata, or null when the collection declares none.</param>
internal sealed record DocumentFacts(
    string SourceId, string DocumentId, string ExtractorId, string MediaType, DateTimeOffset CreatedUtc,
    IReadOnlyDictionary<string, object?>? Metadata = null);

/// <summary>What one write window cost.</summary>
/// <param name="EmbedCalls">
/// Spec 9.5 step a1 calls, <b>counted</b>. One per window on the happy path; on the 6206 retry path
/// it is one plus however many halved calls the retry actually issued, which is
/// <c>ceil(n / max(1, n / 2))</c> and is 3 for a window of 3.
/// </param>
/// <param name="TokensEmbedded">The window's token cost.</param>
/// <param name="UsageFromGenerator">
/// True when the count came from <c>GeneratedEmbeddings.Usage.InputTokenCount</c>, false when it
/// came from SP3's own <c>CountTokens</c> sum. Surfaced as the <c>tokensEmbeddedSource</c>
/// diagnostics key, so nobody has to guess which number they are reading.
/// </param>
internal sealed record WriteWindowResult(int EmbedCalls, long TokensEmbedded, bool UsageFromGenerator);

/// <summary>
/// Spec 9.5's four-step write protocol, in order: embed + upsert per window, then delete, then
/// repair, then the state row.
/// <para>
/// <b>The transaction invariant.</b> No method here calls an SP2 collection method from inside an
/// SP3 <c>ExecuteInTransactionAsync</c> callback. <c>ExecuteInTransactionAsync</c> opens a NEW
/// connection per call and SP2's <c>UpsertAsync</c> and <c>DeleteAsync</c> each wrap themselves in
/// one, so nesting is two connections contending for the WAL write lock — <c>SQLITE_BUSY</c>, not
/// atomicity.
/// </para>
/// </summary>
internal sealed class ChunkWriter(
    IEdgeDatabase database,
    MEVD.VectorStoreCollection<object, Dictionary<string, object?>> collection,
    IEmbeddingGenerator<string, Embedding<float>> generator,
    IChunkTokenizer? tokenizer,
    string dataTable,
    ILogger logger)
{
    /// <summary>
    /// Spec 9.5 step a. <b>a1 is SP3's call, not SP2's</b>: SP3's definition declares the vector
    /// property as <c>ReadOnlyMemory&lt;float&gt;</c> rather than a <c>string</c> source, so
    /// <c>CollectionModel.EmbeddingGenerationRequired</c> is false and <c>ResolveVectorsAsync</c>
    /// takes its pre-computed path. Owning the call is what makes <c>EmbedCalls</c> countable, what
    /// makes <c>TokensEmbedded</c> meterable, and what separates 6206 from 6207 by call site rather
    /// than by guesswork.
    /// </summary>
    public async Task<WriteWindowResult> WriteWindowAsync(
        IReadOnlyList<IdentifiedChunk> window, DocumentFacts facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(facts);

        var texts = new string[window.Count];
        for (var i = 0; i < window.Count; i++)
        {
            texts[i] = window[i].Draft.EmbedText;
        }

        var embedCalls = 1;
        GeneratedEmbeddings<Embedding<float>> embeddings;
        try
        {
            // a1 — ONE call, strictly OUTSIDE any transaction.
            embeddings = await generator.GenerateAsync(texts, options: null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception first) when (first is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // 6206: the embed threw. Halve the batch, log 918, retry the EMBED once. A second
            // failure suspends the run - it is never retried a third time and never silently
            // dropped.
            var half = Math.Max(1, window.Count / 2);
            IngestionLog.EmbedBatchShrunk(logger, window.Count, half, "embed:failed");

            try
            {
                // The retry is COUNTED, not assumed to be one call: a window of five halved to
                // three is ceil(5/3) = 2 calls, a window of three halved to one is 3, and
                // IngestionBudget.MaxTokens meters the same pass. Hard-coding 2 would under-report
                // EmbedCalls on every window whose size is not a power of two.
                var retry = await GenerateInHalvesAsync(texts, half, cancellationToken).ConfigureAwait(false);
                embedCalls += retry.Calls;
                embeddings = retry.Embeddings;
            }
            catch (Exception second) when (second is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new EdgeIngestionException(
                    EdgeErrorCode.IngestionEmbeddingFailed,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Embedding {0} chunks of document '{1}' failed twice, the second time at a batch of {2}.",
                        window.Count,
                        facts.DocumentId,
                        half),
                    second)
                {
                    SourceId = facts.SourceId,
                    DocumentId = facts.DocumentId,
                    Remediation =
                        "The embedding generator is refusing work. Check the model is loaded and the device is not " +
                        "out of memory, then re-run - committed documents skip on the hash gate.",
                };
            }
        }

        if (embeddings.Count != window.Count)
        {
            throw new EdgeIngestionException(
                EdgeErrorCode.IngestionEmbeddingFailed,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The embedding generator returned {0} vectors for {1} inputs.",
                    embeddings.Count,
                    window.Count))
            {
                SourceId = facts.SourceId,
                DocumentId = facts.DocumentId,
                Remediation = "The generator must return one embedding per input, in order.",
            };
        }

        var usage = embeddings.Usage?.InputTokenCount;
        long tokens;
        bool usageFromGenerator;
        if (usage is { } published)
        {
            tokens = published;
            usageFromGenerator = true;
        }
        else
        {
            tokens = 0;
            for (var i = 0; i < window.Count; i++)
            {
                tokens += tokenizer!.CountTokens(texts[i].AsSpan());
            }

            usageFromGenerator = false;
        }

        var vectors = new ReadOnlyMemory<float>[window.Count];
        for (var i = 0; i < window.Count; i++)
        {
            vectors[i] = embeddings[i].Vector;
        }

        await UpsertWindowAsync(window, facts, vectors, cancellationToken).ConfigureAwait(false);
        return new WriteWindowResult(embedCalls, tokens, usageFromGenerator);
    }

    /// <summary>
    /// Step a with a1 answered by vectors another document already holds rather than by the
    /// generator. Every row is built exactly as <see cref="WriteWindowAsync"/> builds it - this
    /// document's key, source, document id, extractor, media type and clock, and the chunk's own
    /// text, offsets and ordinal - so the only thing that comes from the donor is the vector, which
    /// is a function of the embed text and the recipe, both of which the caller has matched.
    /// a2 is the same single upsert, so the window is exactly as atomic as an embedded one.
    /// </summary>
    /// <param name="window">This document's chunks, in write order.</param>
    /// <param name="donorKeys">The donor row holding each chunk's vector, index for index.</param>
    /// <param name="facts">This document's facts.</param>
    /// <param name="dimensions">The collection's vector width.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>
    /// False, with nothing written, when any donor row or vector is missing, unreadable, no longer
    /// the chunk it was matched as, or the wrong width. The caller embeds that window instead.
    /// </returns>
    public async Task<bool> TryWriteReusedWindowAsync(
        IReadOnlyList<IdentifiedChunk> window,
        IReadOnlyList<string> donorKeys,
        DocumentFacts facts,
        int dimensions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(donorKeys);
        ArgumentNullException.ThrowIfNull(facts);

        if (window.Count == 0 || donorKeys.Count != window.Count)
        {
            return false;
        }

        var vectors = await ReadDonorVectorsAsync(window, donorKeys, dimensions, cancellationToken).ConfigureAwait(false);
        if (vectors is null)
        {
            return false;
        }

        await UpsertWindowAsync(window, facts, vectors, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The donor rows' vectors through the collection's own read (one keyed <c>GetAsync</c>, which
    /// opens its own connection and no transaction). Null when anything about them is not exactly
    /// what was matched; a read that throws is the same answer, because reuse is an optimisation
    /// and must never be the reason a document fails.
    /// </summary>
    private async Task<ReadOnlyMemory<float>[]?> ReadDonorVectorsAsync(
        IReadOnlyList<IdentifiedChunk> window,
        IReadOnlyList<string> donorKeys,
        int dimensions,
        CancellationToken cancellationToken)
    {
        var byKey = new Dictionary<string, Dictionary<string, object?>>(donorKeys.Count, StringComparer.Ordinal);
        try
        {
            var options = new MEVD.RecordRetrievalOptions { IncludeVectors = true };
            await foreach (var record in collection.GetAsync(donorKeys.Cast<object>(), options, cancellationToken)
                               .ConfigureAwait(false))
            {
                if (record.TryGetValue(IngestionColumns.Key, out var key) && key is string text)
                {
                    byKey[text] = record;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var vectors = new ReadOnlyMemory<float>[window.Count];
        for (var i = 0; i < window.Count; i++)
        {
            if (!byKey.TryGetValue(donorKeys[i], out var record)
                || !record.TryGetValue(IngestionColumns.ContentHash, out var hash)
                || hash is not byte[] { Length: ContentHash.BlobLength } blob
                || ContentHash.FromBlob(blob) != window[i].ContentHash
                || !record.TryGetValue(IngestionColumns.Embedding, out var embedding)
                || embedding is not ReadOnlyMemory<float> vector
                || vector.Length != dimensions)
            {
                return null;
            }

            vectors[i] = vector;
        }

        return vectors;
    }

    /// <summary>Spec 9.5 step a2: one window's rows in ONE collection upsert, which owns the only transaction.</summary>
    private async Task UpsertWindowAsync(
        IReadOnlyList<IdentifiedChunk> window,
        DocumentFacts facts,
        ReadOnlyMemory<float>[] vectors,
        CancellationToken cancellationToken)
    {
        var records = new List<Dictionary<string, object?>>(window.Count);
        for (var i = 0; i < window.Count; i++)
        {
            records.Add(ToRecord(window[i], facts, vectors[i]));
        }

        try
        {
            // a2 — ONE call. It opens the only transaction in the pair.
            await collection.UpsertAsync(records, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new EdgeIngestionException(
                EdgeErrorCode.IngestionWriteFailed,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Upserting {0} chunks of document '{1}' failed.",
                    window.Count,
                    facts.DocumentId),
                ex)
            {
                SourceId = facts.SourceId,
                DocumentId = facts.DocumentId,
                Remediation =
                    "The write, not the embed, failed - so it is not retried. Inspect the inner " +
                    "EdgeVectorStoreException for the SQLite fault.",
            };
        }
    }

    /// <summary>
    /// Spec 9.5 step b. Deletions run AFTER every addition has landed, so a crash mid-document never
    /// deletes content that has not yet been replaced.
    /// </summary>
    public async Task DeleteAsync(
        IReadOnlyList<string> keys, int batchSize, DocumentFacts facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(facts);

        for (var offset = 0; offset < keys.Count; offset += batchSize)
        {
            var window = keys.Skip(offset).Take(batchSize).Cast<object>().ToList();
            try
            {
                await collection.DeleteAsync(window, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                throw new EdgeIngestionException(
                    EdgeErrorCode.IngestionWriteFailed,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Deleting {0} chunks of document '{1}' failed.",
                        window.Count,
                        facts.DocumentId),
                    ex)
                {
                    SourceId = facts.SourceId,
                    DocumentId = facts.DocumentId,
                };
            }
        }
    }

    /// <summary>
    /// Spec 9.5 step c. SP3's own transaction, batched <c>UPDATE</c>s. It never recomputes a vector
    /// and never touches the <c>vec0</c> row, because <c>vec0</c> is keyed on <c>_rowid</c> and an
    /// <c>UPDATE</c> does not move it.
    /// <para>
    /// It DOES fire SP1's <c>"&lt;fts&gt;_au"</c> trigger, which is <c>AFTER UPDATE ON &lt;data&gt;</c>
    /// unqualified and performs an FTS5 delete-plus-insert per row — so inserting one paragraph at
    /// the top of a 500-chunk document is one embedding and 499 FTS5 delete/insert pairs. That is
    /// the honest number, and <c>IngestionOptions.RepairOrdinals</c> exists to turn it off.
    /// </para>
    /// </summary>
    public async Task RepairAsync(
        IReadOnlyList<IdentifiedChunk> repaired, DocumentFacts facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repaired);
        ArgumentNullException.ThrowIfNull(facts);

        if (repaired.Count == 0)
        {
            return;
        }

        var sql = $"""
                   UPDATE "{dataTable}"
                   SET "{IngestionColumns.Ordinal}" = $o,
                       "{IngestionColumns.CharStart}" = $s,
                       "{IngestionColumns.CharEnd}" = $e,
                       "{IngestionColumns.HeadingPath}" = $h,
                       "{IngestionColumns.Page}" = $p,
                       "{IngestionColumns.BlockKind}" = $b,
                       "{IngestionColumns.Text}" = $text,
                       "{IngestionColumns.TokenCount}" = $tokens
                   WHERE "{IngestionColumns.Key}" = $k
                   """;

        await database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                foreach (var chunk in repaired)
                {
                    await ExecuteAsync(
                        connection,
                        transaction,
                        sql,
                        [
                            new SqliteParameter("$o", chunk.Draft.Ordinal),
                            new SqliteParameter("$s", chunk.Draft.CharStart),
                            new SqliteParameter("$e", chunk.Draft.CharEnd),
                            new SqliteParameter("$h", chunk.Draft.Breadcrumb ?? string.Empty),
                            new SqliteParameter("$p", chunk.Draft.Page),
                            new SqliteParameter("$b", chunk.Draft.Kind.ToString()),
                            new SqliteParameter("$text", chunk.Draft.Text),
                            new SqliteParameter("$tokens", chunk.Draft.TokenCount),
                            new SqliteParameter("$k", chunk.Key),
                        ],
                        ct).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);

        IngestionLog.OrdinalsRepaired(logger, facts.DocumentId, repaired.Count);
    }

    /// <summary>
    /// Deletes every chunk of one document, without reading its keys first, inside a transaction
    /// the CALLER owns, which is how the document's state row changes with them. Plain SQL on the caller's connection: no SP2
    /// collection method, so the transaction invariant holds.
    /// </summary>
    public async Task<int> DeleteDocumentChunksAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourceId,
        string documentId,
        CancellationToken cancellationToken)
    {
        return await ExecuteAsync(
            connection,
            transaction,
            $"""
             DELETE FROM "{dataTable}"
             WHERE "{IngestionColumns.SourceId}" = $s AND "{IngestionColumns.DocumentId}" = $d
             """,
            [new SqliteParameter("$s", sourceId), new SqliteParameter("$d", documentId)],
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes every chunk carrying one source id, inside a transaction the caller owns. By source
    /// rather than document by document, so chunks no state row accounts for - a run suspended
    /// mid-document leaves exactly those - go with the rest.
    /// </summary>
    public async Task<int> DeleteSourceChunksAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourceId,
        CancellationToken cancellationToken)
    {
        return await ExecuteAsync(
            connection,
            transaction,
            $"""DELETE FROM "{dataTable}" WHERE "{IngestionColumns.SourceId}" = $s""",
            [new SqliteParameter("$s", sourceId)],
            cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, object?> ToRecord(
        IdentifiedChunk chunk, DocumentFacts facts, ReadOnlyMemory<float> embedding)
    {
        var draft = chunk.Draft;
        var ingested = new IngestedChunk(
            chunk.Key,
            facts.SourceId,
            facts.DocumentId,
            draft.Ordinal,
            draft.Text,
            draft.Breadcrumb,
            draft.CharStart,
            draft.CharEnd,
            draft.TokenCount,
            draft.Page,
            draft.Kind.ToString(),
            facts.ExtractorId,
            facts.MediaType,
            chunk.ContentHash,
            facts.CreatedUtc);

        // The receiving document's metadata, also when the vector came from a donor.
        if (facts.Metadata is { } metadata)
        {
            ingested = ingested with { Metadata = metadata };
        }

        return new Dictionary<string, object?>(ingested.ToRecord(embedding), StringComparer.Ordinal);
    }

    /// <summary>
    /// Writes selected metadata onto every stored chunk of one document, touching no vector. An
    /// unchanged chunk gets its new filter and display values here, and it runs before any embed
    /// so an access restriction lands whether or not the rest of the document succeeds. The
    /// transaction is the CALLER's: the runner marks the state row in the same one, so changed rows
    /// and the checkpoint that vouched for them cannot part.
    /// </summary>
    public async Task SetMetadataAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourceId,
        string documentId,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        if (values.Count == 0)
        {
            return;
        }

        // Field names are validated identifiers; the values are bound.
        var assignments = new List<string>(values.Count);
        var parameters = new List<SqliteParameter> { new("$s", sourceId), new("$d", documentId) };
        foreach (var (column, value) in values)
        {
            var name = "$m" + assignments.Count.ToString(CultureInfo.InvariantCulture);
            assignments.Add($"\"{column}\"={name}");
            parameters.Add(new SqliteParameter(name, value ?? DBNull.Value));
        }

        var sql = $"""
                   UPDATE "{dataTable}" SET {string.Join(",", assignments)}
                   WHERE "{IngestionColumns.SourceId}" = $s AND "{IngestionColumns.DocumentId}" = $d
                   """;

        await ExecuteAsync(connection, transaction, sql, parameters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asserts, in the caller's transaction, that no chunk of a document is left, or none that
    /// carries another value than <paramref name="values"/>. A trigger can turn a delete or an
    /// update into nothing without an error, so where a chunk that stays put would be served to the
    /// wrong reader the table is asked.
    /// </summary>
    /// <param name="connection">The caller's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="sourceId">The source.</param>
    /// <param name="documentId">The document.</param>
    /// <param name="values">The non-null values a remaining chunk must carry. Empty when none may remain.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="EdgeIngestionException">6207.</exception>
    public async Task ThrowIfChunksRemainAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourceId,
        string documentId,
        IReadOnlyList<KeyValuePair<string, object?>> values,
        CancellationToken cancellationToken)
    {
        var other = string.Join(
            " OR ", values.Select((v, i) => string.Create(CultureInfo.InvariantCulture, $"\"{v.Key}\" IS NOT $m{i}")));
        var remaining = await ScalarAsync<long>(
            connection,
            transaction,
            $"""
             SELECT COUNT(*) FROM "{dataTable}"
             WHERE "{IngestionColumns.SourceId}" = $s AND "{IngestionColumns.DocumentId}" = $d
             {(other.Length == 0 ? string.Empty : $"AND ({other})")}
             """,
            [
                new("$s", sourceId),
                new("$d", documentId),
                .. values.Select((v, i) => new SqliteParameter(string.Create(CultureInfo.InvariantCulture, $"$m{i}"), v.Value)),
            ],
            cancellationToken).ConfigureAwait(false);
        if (remaining != 0)
        {
            throw new EdgeIngestionException(
                EdgeErrorCode.IngestionWriteFailed,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} stored chunks of document '{1}' did not take a write that reported no error.",
                    remaining,
                    documentId))
            {
                SourceId = sourceId,
                DocumentId = documentId,
                Remediation = "Remove the trigger that suppresses or rewrites writes to the collection's table.",
            };
        }
    }

    private async Task<(GeneratedEmbeddings<Embedding<float>> Embeddings, int Calls)> GenerateInHalvesAsync(
        string[] texts, int half, CancellationToken cancellationToken)
    {
        var combined = new GeneratedEmbeddings<Embedding<float>>();
        long? inputTokens = null;
        var sawUsage = false;
        var calls = 0;

        for (var offset = 0; offset < texts.Length; offset += half)
        {
            var slice = texts.Skip(offset).Take(half).ToList();
            var part = await generator.GenerateAsync(slice, options: null, cancellationToken).ConfigureAwait(false);
            calls++;
            foreach (var embedding in part)
            {
                combined.Add(embedding);
            }

            if (part.Usage?.InputTokenCount is { } tokens)
            {
                sawUsage = true;
                inputTokens = (inputTokens ?? 0) + tokens;
            }
        }

        if (sawUsage)
        {
            combined.Usage = new UsageDetails { InputTokenCount = inputTokens };
        }

        return (combined, calls);
    }
}
