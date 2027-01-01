using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DataIngestion;
using Microsoft.Extensions.VectorData.ProviderServices;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Sqlite;
using Qavren.Edge.VectorData;
using MEVD = Microsoft.Extensions.VectorData;

namespace Qavren.Edge.Ingestion.DataIngestion;

/// <summary>
/// Writes MEDI chunks into an SP2 collection shaped by <see cref="IngestionSchema.BuildDefinition(int, string, bool)"/>
/// (spec 11, plan task 6.3 step 4), so a MEDI pipeline and SP3's own <see cref="IIngestionPipeline"/>
/// can share one collection and one search.
/// <para>
/// <b>Content-hash incremental re-index is NOT available on this path.</b> MEDI's model has nowhere
/// to put a document hash, a recipe hash or a state row, so this writer cannot know whether a
/// document changed. Every <see cref="WriteAsync"/> is therefore a <b>full rewrite</b> of each
/// document it sees: every chunk is embedded again and upserted, and any previously stored chunk of
/// that document that the new set does not contain is deleted afterwards. On a phone that is the
/// difference between a run that skips ninety-nine unchanged files and one that re-embeds all
/// hundred — <see cref="IIngestionPipeline"/> is what a device should use; this type exists so the
/// MEDI ecosystem can reach an SP2 collection at all.
/// </para>
/// <para>
/// Rows are written through <see cref="IngestedChunk.ToRecord"/> with the identity SP3 derives
/// (spec 9.3: source id, document id, the embed-text hash and a duplicate ordinal), so a document
/// written here and later re-indexed by <see cref="IIngestionPipeline"/> diffs cleanly instead of
/// duplicating. Chunks that came through <see cref="EdgeChunkerMediAdapter"/> carry their offsets,
/// token count, kind and page; chunks from any other MEDI chunker get <c>-1</c> offsets, a token
/// count from the optional tokenizer (or 0), <see cref="DocumentBlockKind.Paragraph"/> and page
/// <c>-1</c>. The embedded text is <see cref="EdgeChunkerMediAdapter.EmbedTextKey"/> when present
/// and the chunk's <c>Content</c> otherwise — MEDI's own writer embeds <c>Content</c> too.
/// </para>
/// <para>
/// Additions land before stale-key deletions, per document, except that chunks with changed access
/// values are deleted first. Nothing here opens a transaction around a collection call (spec 9.5's
/// invariant): the stored-key read is one connection, each upsert is SP2's own transaction, and the
/// stale-key delete is SP2's <c>DeleteAsync</c>.
/// </para>
/// </summary>
public sealed class EdgeVectorStoreMediWriter : IngestionChunkWriter<string>
{
    private readonly MEVD.VectorStoreCollection<object, Dictionary<string, object?>> _collection;
    private readonly IEdgeDatabase _database;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _generator;
    private readonly IChunkTokenizer? _tokenizer;
    private readonly string _sourceId;
    private readonly string _dataTable;
    private readonly int _batchSize;
    private readonly TimeProvider _time;

    /// <summary>Creates the writer.</summary>
    /// <param name="collection">
    /// An SP2 dynamic collection over the ingestion schema — what <c>EdgeVectorStore.GetDynamicCollection</c>
    /// returns for <see cref="IngestionSchema.BuildDefinition(int, string, bool)"/>. Its data table and database are
    /// resolved through <c>GetService</c>, so any other provider's collection is refused.
    /// </param>
    /// <param name="generator">The embedding generator. Called once per batch, outside any transaction.</param>
    /// <param name="sourceId">The source id every row carries; the identity's first input.</param>
    /// <param name="tokenizer">Counts tokens for chunks that carry no count. Null stores 0 for them.</param>
    /// <param name="batchSize">Chunks per embed-and-upsert pair. 32 matches <c>IngestionOptions.WriteBatchSize</c>.</param>
    /// <param name="timeProvider">Stamps <c>created_utc</c>. Null is the system clock.</param>
    public EdgeVectorStoreMediWriter(
        MEVD.VectorStoreCollection<object, Dictionary<string, object?>> collection,
        IEmbeddingGenerator<string, Embedding<float>> generator,
        string sourceId,
        IChunkTokenizer? tokenizer = null,
        int batchSize = 32,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        DocumentIdEncoding.ThrowIfInvalid(sourceId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        _collection = collection;
        _generator = generator;
        _sourceId = sourceId;
        _tokenizer = tokenizer;
        _batchSize = batchSize;
        _time = timeProvider ?? TimeProvider.System;

        _database = collection.GetService(typeof(IEdgeDatabase)) as IEdgeDatabase
            ?? throw new ArgumentException(
                "The collection is not a Qavren.Edge.VectorData collection: it did not expose IEdgeDatabase through " +
                "GetService. EdgeVectorStoreMediWriter writes SP2 collections only.",
                nameof(collection));

        _dataTable = (collection.GetService(typeof(EdgeVectorSchema)) as EdgeVectorSchema)?.DataTable
            ?? collection.Name;
    }

    /// <summary>The source id every written row carries.</summary>
    public string SourceId => _sourceId;

    /// <summary>
    /// The selected metadata fields the collection declares: the list given to
    /// <see cref="IngestionSchema.BuildDefinition(int, string, bool, IEnumerable{IngestionMetadataField})"/>.
    /// A value is read from the chunk's own metadata under the field's name, which is where the
    /// host's pipeline puts it. A display field falls back to the document's
    /// <see cref="EdgeDocumentConverter.DocumentMetadataPrefix"/> root fact; an access field never
    /// does, and a chunk without a valid one fails the write after the document's stored chunks are
    /// deleted. An access value belongs to the document: every chunk of one document must carry
    /// the same one. Earlier chunks with different access values are deleted before embedding.
    /// Each field's kind must be the one <c>AddIngestion</c> recorded for the collection. A
    /// collection with no record is refused.
    /// </summary>
    public IReadOnlyList<IngestionMetadataField> MetadataFields
    {
        get;
        init => field = Array.AsReadOnly((value ?? throw new EdgeConfigurationException(
            EdgeErrorCode.IngestionOptionsInvalid, "MetadataFields cannot be null.")).ToArray());
    } = [];

    /// <inheritdoc />
    public override async Task WriteAsync(
        IAsyncEnumerable<IngestionChunk<string>> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        await ValidateMetadataAsync(cancellationToken).ConfigureAwait(false);

        if (_collection is EdgeDynamicVectorStoreCollection managed)
        {
            await managed.ValidateWriterAsync(_generator, cancellationToken).ConfigureAwait(false);
        }

        var documents = new Dictionary<string, DocumentState>(StringComparer.Ordinal);
        var createdUtc = _time.GetUtcNow();
        var hasAccess = MetadataFields.Any(field => field.Kind == IngestionMetadataKind.Access);

        await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            var documentId = chunk.Document.Identifier;
            DocumentIdEncoding.ThrowIfInvalid(documentId);
            if (!documents.TryGetValue(documentId, out var state))
            {
                HashSet<string> keys;
                try
                {
                    keys = await ReadStoredKeysAsync(
                        documentId, hasAccess ? CancellationToken.None : cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (hasAccess)
                {
                    throw AccessEnforcementFailed(documentId, ex);
                }

                state = new DocumentState(documentId, keys);
                documents.Add(documentId, state);
            }

            Dictionary<string, object?>? selected = null;
            if (MetadataFields.Count != 0)
            {
                try
                {
                    selected = SelectedMetadata.Select(
                        MetadataFields,
                        key => chunk.HasMetadata && chunk.Metadata.TryGetValue(key, out var value)
                            ? Convert.ToString(value, CultureInfo.InvariantCulture)
                            : null,
                        key => RootFact(chunk.Document, EdgeDocumentConverter.DocumentMetadataPrefix + key),
                        _sourceId,
                        state.DocumentId);

                    foreach (var field in MetadataFields)
                    {
                        if (field.Kind == IngestionMetadataKind.Access && state.Access is not null
                            && !Equals(selected[field.Name], state.Access[field.Name]))
                        {
                            throw new EdgeIngestionException(
                                EdgeErrorCode.IngestionMetadataInvalid,
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Document '{0}' supplies more than one value for the access field '{1}'.",
                                    state.DocumentId,
                                    field.Name))
                            {
                                SourceId = _sourceId,
                                DocumentId = state.DocumentId,
                                Remediation = "Put the same access value on every chunk of a document.",
                            };
                        }
                    }
                }
                catch (Exception ex) when (hasAccess)
                {
                    var invalid = ex as EdgeIngestionException;
                    if (invalid?.Code != EdgeErrorCode.IngestionMetadataInvalid)
                    {
                        invalid = new EdgeIngestionException(
                            EdgeErrorCode.IngestionMetadataInvalid,
                            $"Selected metadata could not be read for source '{_sourceId}', document '{state.DocumentId}'.",
                            ex)
                        {
                            SourceId = _sourceId,
                            DocumentId = state.DocumentId,
                        };
                    }

                    try
                    {
                        await DeleteDocumentAsync(state.DocumentId).ConfigureAwait(false);
                    }
                    catch (Exception enforcementFailure)
                    {
                        throw AccessEnforcementFailed(state.DocumentId, enforcementFailure, invalid);
                    }

                    throw invalid;
                }

                if (state.Access is null)
                {
                    state.Access = selected;
                    if (state.StoredKeys.Count != 0)
                    {
                        try
                        {
                            var deleted = await DeleteChangedAccessAsync(state.DocumentId, selected).ConfigureAwait(false);
                            state.StoredKeys.ExceptWith(deleted);
                        }
                        catch (Exception ex)
                        {
                            throw AccessEnforcementFailed(state.DocumentId, ex);
                        }
                    }
                }
            }

            state.Pending.Add((chunk, selected));
            if (state.Pending.Count >= _batchSize)
            {
                await FlushAsync(state, createdUtc, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var state in documents.Values)
        {
            await FlushAsync(state, createdUtc, cancellationToken).ConfigureAwait(false);

            var stale = state.StoredKeys.Where(k => !state.WrittenKeys.Contains(k)).Cast<object>();
            foreach (var window in stale.Chunk(Math.Min(_batchSize, 512)))
            {
                await _collection.DeleteAsync(window, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        // The collection and the generator are the caller's; this writer owns nothing disposable.
        base.Dispose(disposing);
    }

    private async Task ValidateMetadataAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (MetadataFields.Any(field => field is not null && field.Type is null))
            {
                throw new ArgumentException("A metadata field has no type.");
            }

            _ = IngestionSchema.BuildDefinition(
                1, MEVD.DistanceFunction.CosineDistance, fullTextIndexed: false, MetadataFields);
        }
        catch (ArgumentException ex)
        {
            throw new EdgeConfigurationException(EdgeErrorCode.IngestionOptionsInvalid, ex.Message, ex);
        }

#pragma warning disable MEVD9001 // CollectionModel is the provider's experimental model service.
        if (MetadataFields.Count != 0)
        {
            var model = _collection.GetService(typeof(CollectionModel)) as CollectionModel;
            foreach (var field in MetadataFields)
            {
                if (model is null || !model.DataProperties.Any(property =>
                    string.Equals(property.ModelName, field.Name, StringComparison.Ordinal)
                    && string.Equals(property.StorageName, field.Name, StringComparison.Ordinal)
                    && property.Type == field.Type))
                {
                    throw new EdgeConfigurationException(
                        EdgeErrorCode.IngestionCollectionSchemaMismatch,
                        $"Collection '{_dataTable}' does not expose a matching data property for metadata field '{field.Name}'. " +
                        "Open the collection with a definition including the metadata fields using the four-argument " +
                        "IngestionSchema.BuildDefinition.");
                }
            }
        }
#pragma warning restore MEVD9001

        var reserved = IngestionSchema.BuildDefinition(
            1, MEVD.DistanceFunction.CosineDistance, fullTextIndexed: false)
            .Properties.Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        reserved.Add("_rowid");
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var columns = await connection.QueryAsync(
                "SELECT name, type FROM pragma_table_info($t)",
                reader => (Name: reader.GetString(0), Type: reader.GetString(1)),
                [new SqliteParameter("$t", _dataTable)],
                cancellationToken).ConfigureAwait(false);
            var metadata = columns.Where(column => !reserved.Contains(column.Name)
                    && (MatchesAffinity(column.Type, typeof(string)) || MatchesAffinity(column.Type, typeof(long))))
                .ToDictionary(column => column.Name, column => column.Type, StringComparer.OrdinalIgnoreCase);
            var undeclared = metadata
                .Where(column => !MetadataFields.Any(field =>
                    string.Equals(field.Name, column.Key, StringComparison.OrdinalIgnoreCase)))
                .Select(column => $"{column.Key} ({column.Value})")
                .ToArray();
            if (undeclared.Length != 0)
            {
                throw new EdgeConfigurationException(
                    EdgeErrorCode.IngestionCollectionSchemaMismatch,
                    $"Writer metadata declarations do not match collection '{_dataTable}': " +
                    $"undeclared columns: {string.Join(", ", undeclared)}.");
            }

            foreach (var field in MetadataFields)
            {
                if (!metadata.TryGetValue(field.Name, out var type) || !MatchesAffinity(type, field.Type))
                {
                    throw new EdgeConfigurationException(
                        EdgeErrorCode.IngestionCollectionSchemaMismatch,
                        $"Metadata field '{field.Name}' has no matching column type in collection '{_dataTable}'.");
                }

                if (field.Kind == IngestionMetadataKind.Access && field.Type == typeof(string)
                    && !ColumnCollation.IsBinary(connection, _dataTable, field.Name))
                {
                    throw new EdgeConfigurationException(
                        EdgeErrorCode.IngestionCollectionSchemaMismatch,
                        $"Access field '{field.Name}' in collection '{_dataTable}' is not known to compare as BINARY; " +
                        "a filter for one value could match others. " +
                        "Remediation: declare the field under a new name and drop this column.");
                }
            }
        }

        await MetadataKindRecord.VerifyAsync(_database, _dataTable, MetadataFields, cancellationToken).ConfigureAwait(false);

        static bool MatchesAffinity(string type, Type expected)
        {
            if (type.Contains("INT", StringComparison.OrdinalIgnoreCase))
            {
                return expected == typeof(long);
            }

            return expected == typeof(string)
                && (type.Contains("CHAR", StringComparison.OrdinalIgnoreCase)
                    || type.Contains("CLOB", StringComparison.OrdinalIgnoreCase)
                    || type.Contains("TEXT", StringComparison.OrdinalIgnoreCase));
        }
    }

    private async Task FlushAsync(DocumentState state, DateTimeOffset createdUtc, CancellationToken cancellationToken)
    {
        if (state.Pending.Count == 0)
        {
            return;
        }

        var window = state.Pending.ToList();
        state.Pending.Clear();

        var embedTexts = new string[window.Count];
        for (var i = 0; i < window.Count; i++)
        {
            embedTexts[i] = EmbedTextOf(window[i].Chunk);
        }

        var embeddings = await _generator.GenerateAsync(embedTexts, options: null, cancellationToken)
            .ConfigureAwait(false);
        if (embeddings.Count != window.Count)
        {
            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The embedding generator returned {0} vectors for {1} inputs.",
                    embeddings.Count,
                    window.Count));
        }

        var records = new List<Dictionary<string, object?>>(window.Count);
        for (var i = 0; i < window.Count; i++)
        {
            var chunk = window[i].Chunk;
            var contentHash = ContentHash.OfText(embedTexts[i]);
            state.DuplicateOrdinals.TryGetValue(contentHash, out var duplicateOrdinal);
            state.DuplicateOrdinals[contentHash] = duplicateOrdinal + 1;

            var key = ContentHash.Combine(
                [
                    ContentHash.OfText(_sourceId),
                    ContentHash.OfText(state.DocumentId),
                    contentHash,
                    new ContentHash((UInt128)(uint)duplicateOrdinal),
                ]).ToHex();

            var ingested = new IngestedChunk(
                key,
                _sourceId,
                state.DocumentId,
                ReadInt(chunk, EdgeChunkerMediAdapter.OrdinalKey) ?? state.NextOrdinal,
                chunk.Content,
                chunk.Context,
                ReadInt(chunk, EdgeChunkerMediAdapter.CharStartKey) ?? -1,
                ReadInt(chunk, EdgeChunkerMediAdapter.CharEndKey) ?? -1,
                ReadInt(chunk, EdgeChunkerMediAdapter.TokenCountKey)
                    ?? _tokenizer?.CountTokens(embedTexts[i].AsSpan())
                    ?? 0,
                ReadInt(chunk, EdgeChunkerMediAdapter.PageKey) ?? -1,
                ReadString(chunk, EdgeChunkerMediAdapter.BlockKindKey) ?? nameof(DocumentBlockKind.Paragraph),
                RootFact(chunk.Document, EdgeDocumentConverter.ExtractorIdKey) ?? EdgeDocumentConverter.DefaultExtractorId,
                RootFact(chunk.Document, EdgeDocumentConverter.MediaTypeKey) ?? EdgeDocumentConverter.DefaultMediaType,
                contentHash,
                createdUtc);
            if (window[i].Metadata is { } selected)
            {
                ingested = ingested with { Metadata = selected };
            }

            state.NextOrdinal++;
            state.WrittenKeys.Add(key);
            records.Add(new Dictionary<string, object?>(ingested.ToRecord(embeddings[i].Vector), StringComparer.Ordinal));
        }

        await _collection.UpsertAsync(records, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HashSet<string>> ReadStoredKeysAsync(string documentId, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var keys = await connection.QueryAsync(
                $"""
                 SELECT "{IngestionColumns.Key}" FROM "{_dataTable}"
                 WHERE "{IngestionColumns.SourceId}" = $s AND "{IngestionColumns.DocumentId}" = $d
                 """,
                reader => reader.GetString(0),
                [new SqliteParameter("$s", _sourceId), new SqliteParameter("$d", documentId)],
                cancellationToken).ConfigureAwait(false);

            return new HashSet<string>(keys, StringComparer.Ordinal);
        }
    }

    private EdgeIngestionException AccessEnforcementFailed(
        string documentId, Exception failure, EdgeIngestionException? invalid = null) =>
        new(
            EdgeErrorCode.IngestionCheckpointWriteFailed,
            $"Access could not be enforced for source '{_sourceId}', document '{documentId}'; " +
            "stored chunks may still carry the old value.",
            invalid is null ? failure : new AggregateException(failure, invalid))
        {
            SourceId = _sourceId,
            DocumentId = documentId,
            Remediation = "Do not serve searches relying on the new access value until enforcement succeeds.",
        };

    private Task<int> DeleteDocumentAsync(string documentId) =>
        _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.Transaction = transaction;
                    command.CommandText =
                        $"""
                         DELETE FROM "{_dataTable}"
                         WHERE "{IngestionColumns.SourceId}" = $s AND "{IngestionColumns.DocumentId}" = $d
                         """;
                    command.Parameters.Add(new SqliteParameter("$s", _sourceId));
                    command.Parameters.Add(new SqliteParameter("$d", documentId));
                    return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            },
            CancellationToken.None);

    /// <summary>Plain SQL in its own transaction, around no collection call (spec 9.5).</summary>
    private Task<HashSet<string>> DeleteChangedAccessAsync(
        string documentId, Dictionary<string, object?> values)
    {
        // Field names are validated identifiers; IS NOT also treats NULL as different.
        var differences = new List<string>();
        var parameters = new List<SqliteParameter> { new("$s", _sourceId), new("$d", documentId) };
        foreach (var field in MetadataFields)
        {
            if (field.Kind == IngestionMetadataKind.Access)
            {
                var name = "$m" + differences.Count.ToString(CultureInfo.InvariantCulture);
                differences.Add($"\"{field.Name}\" IS NOT {name}");
                parameters.Add(new SqliteParameter(name, values[field.Name]));
            }
        }

        if (differences.Count == 0)
        {
            return Task.FromResult(new HashSet<string>(StringComparer.Ordinal));
        }

        return _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.Transaction = transaction;
                    command.CommandText =
                        $"""
                         DELETE FROM "{_dataTable}"
                         WHERE "{IngestionColumns.SourceId}" = $s AND "{IngestionColumns.DocumentId}" = $d
                           AND ({string.Join(" OR ", differences)})
                         RETURNING "{IngestionColumns.Key}"
                         """;
                    command.Parameters.AddRange(parameters);
                    var deleted = new HashSet<string>(StringComparer.Ordinal);
                    var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            deleted.Add(reader.GetString(0));
                        }
                    }

                    return deleted;
                }
            },
            CancellationToken.None);
    }

    private static string EmbedTextOf(IngestionChunk<string> chunk) =>
        ReadString(chunk, EdgeChunkerMediAdapter.EmbedTextKey) ?? chunk.Content;

    private static string? ReadString(IngestionChunk<string> chunk, string key) =>
        chunk.HasMetadata && chunk.Metadata.TryGetValue(key, out var value) ? value as string : null;

    private static int? ReadInt(IngestionChunk<string> chunk, string key) =>
        chunk.HasMetadata && chunk.Metadata.TryGetValue(key, out var value) && value is int number ? number : null;

    private static string? RootFact(IngestionDocument document, string key)
    {
        if (document.Sections.Count == 0 || !document.Sections[0].HasMetadata)
        {
            return null;
        }

        return document.Sections[0].Metadata.TryGetValue(key, out var value) ? value as string : null;
    }

    private sealed class DocumentState(string documentId, HashSet<string> storedKeys)
    {
        public string DocumentId { get; } = documentId;

        public HashSet<string> StoredKeys { get; } = storedKeys;

        public HashSet<string> WrittenKeys { get; } = new(StringComparer.Ordinal);

        public List<(IngestionChunk<string> Chunk, Dictionary<string, object?>? Metadata)> Pending { get; } = [];

        public Dictionary<ContentHash, int> DuplicateOrdinals { get; } = [];

        /// <summary>The first chunk's selection, which every later chunk's access values must equal.</summary>
        public Dictionary<string, object?>? Access { get; set; }

        public int NextOrdinal { get; set; }
    }
}
