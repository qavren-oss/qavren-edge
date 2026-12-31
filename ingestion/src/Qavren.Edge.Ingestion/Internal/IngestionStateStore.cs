using System.Globalization;
using Microsoft.Data.Sqlite;
using Qavren.Edge.Sqlite;
using static Qavren.Edge.VectorData.Internal.SqliteTransactionCommands;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>One row of <c>&lt;prefix&gt;_document</c>.</summary>
/// <param name="SourceId">The source.</param>
/// <param name="DocumentId">The document.</param>
/// <param name="ContentHash">The source bytes' hash, or <see cref="Ingestion.ContentHash.Zero"/>.</param>
/// <param name="RecipeHash">The recipe the chunks were produced under.</param>
/// <param name="SizeBytes">The declared size at the time, or null.</param>
/// <param name="ModifiedUtc">The declared mtime at the time, or null.</param>
/// <param name="ExtractorId">The extractor that produced it.</param>
/// <param name="ChunkCount">Chunks currently stored for it.</param>
/// <param name="Status">One of <see cref="IngestionDocumentStatus"/>.</param>
/// <param name="Error">The last failure message, when the status is <c>Failed</c>.</param>
/// <param name="LastRunId">The run that last touched it. Drives pruning.</param>
/// <param name="UpdatedUtc">When the row was written.</param>
/// <param name="MetadataHash">The selected-metadata fingerprint the row was written under, or zero.</param>
internal sealed record IngestionDocumentState(
    string SourceId,
    string DocumentId,
    ContentHash ContentHash,
    ContentHash RecipeHash,
    long? SizeBytes,
    DateTimeOffset? ModifiedUtc,
    string? ExtractorId,
    int ChunkCount,
    string Status,
    string? Error,
    string? LastRunId,
    DateTimeOffset UpdatedUtc,
    ContentHash MetadataHash = default);

/// <summary>The four populations spec 12's diagnostics keys report.</summary>
/// <param name="Documents">All state rows.</param>
/// <param name="Indexed">Rows whose status is <c>Indexed</c>.</param>
/// <param name="Failed">Rows whose status is <c>Failed</c>.</param>
/// <param name="NoTextLayer">Rows whose status is <c>NoTextLayer</c>.</param>
/// <param name="Stale">Rows not stamped by the newest run over their own source.</param>
/// <param name="RecipeStale">Rows whose stored recipe hash differs from the current one.</param>
internal sealed record IngestionStateCounts(
    int Documents, int Indexed, int Failed, int NoTextLayer, int Stale, int RecipeStale);

/// <summary>The newest <c>&lt;prefix&gt;_run</c> row.</summary>
/// <param name="RunId">Its id.</param>
/// <param name="Outcome">Its outcome, parsed.</param>
/// <param name="SuspendReason">Its suspend reason.</param>
/// <param name="StartedUtc">When it started.</param>
internal sealed record IngestionRunSummary(
    string RunId, IngestionRunOutcome? Outcome, string? SuspendReason, DateTimeOffset StartedUtc);

/// <summary>
/// Plain SQL through <see cref="IEdgeDatabase"/> over the three tables
/// <see cref="IngestionSchema.BuildStateSql"/> created. It opens its own connections and its own
/// transactions and never calls an SP2 collection method — the transaction invariant of spec 9.5
/// is a property of who calls what, and this type is one half of it.
/// </summary>
internal sealed class IngestionStateStore
{
    private readonly IEdgeDatabase _database;
    private readonly string _prefix;

    // The column exists only where a collection of this prefix has declared selected metadata, so
    // it is looked up by VerifyAsync, which every run calls first. A run that declares no field
    // still writes it: the zero fingerprint it writes withdraws the one an earlier declaration
    // left. Every other reader gets a zero fingerprint.
    private string _metadataHash = "NULL";

    public IngestionStateStore(IEdgeDatabase database, string tablePrefix)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(tablePrefix);

        _database = database;
        _prefix = tablePrefix;
        DocumentTable = tablePrefix + "_document";
        RunTable = tablePrefix + "_run";
        MetaTable = tablePrefix + "_meta";
    }

    public string DocumentTable { get; }

    public string RunTable { get; }

    public string MetaTable { get; }

    /// <summary>
    /// Asserts the tables exist, the schema version is this build's and the hash algorithm matches.
    /// Raised here rather than mis-diffing later.
    /// </summary>
    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var present = await connection.ScalarAsync<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ($d,$r,$m)",
                [
                    new SqliteParameter("$d", DocumentTable),
                    new SqliteParameter("$r", RunTable),
                    new SqliteParameter("$m", MetaTable),
                ],
                cancellationToken).ConfigureAwait(false);

            if (present != 3)
            {
                throw new EdgeIngestionStateException(
                    EdgeErrorCode.IngestionStateMissing,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The ingestion state tables '{0}', '{1}' and '{2}' are not all present in database '{3}'.",
                        DocumentTable,
                        RunTable,
                        MetaTable,
                        _database.Name))
                {
                    Remediation =
                        "Call AddIngestion(version) on the builder so its migration runs, and make sure the host " +
                        "has started before the first RunAsync.",
                };
            }

            if (await connection.ScalarAsync<long>(
                "SELECT COUNT(*) FROM pragma_table_info($t) WHERE name = $c",
                [new SqliteParameter("$t", DocumentTable), new SqliteParameter("$c", IngestionMetadataMigration.HashColumn)],
                cancellationToken).ConfigureAwait(false) != 0)
            {
                _metadataHash = $"\"{IngestionMetadataMigration.HashColumn}\"";
            }

            var storedVersion = await MetaAsync(
                connection, IngestionSchema.MetaSchemaVersionKey, cancellationToken).ConfigureAwait(false);
            if (!int.TryParse(storedVersion, CultureInfo.InvariantCulture, out var version)
                || version != IngestionSchema.StateSchemaVersion)
            {
                throw new EdgeIngestionStateException(
                    EdgeErrorCode.IngestionStateSchemaUnsupported,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The ingestion state schema on disk reports version '{0}'; this build writes version {1}.",
                        storedVersion ?? "(absent)",
                        IngestionSchema.StateSchemaVersion))
                {
                    ExpectedSchemaVersion = IngestionSchema.StateSchemaVersion,
                    ActualSchemaVersion = int.TryParse(storedVersion, CultureInfo.InvariantCulture, out var actual)
                        ? actual
                        : null,
                    Remediation =
                        "This database was written by a newer Qavren.Edge.Ingestion. Upgrade the package, or drop " +
                        "the state tables and re-ingest.",
                };
            }

            var algorithm = await MetaAsync(
                connection, IngestionSchema.MetaHashAlgorithmKey, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(algorithm, ContentHash.AlgorithmId, StringComparison.Ordinal))
            {
                throw new EdgeIngestionStateException(
                    EdgeErrorCode.IngestionHashAlgorithmMismatch,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "The ingestion state was written with hash algorithm '{0}'; this build uses '{1}'.",
                        algorithm ?? "(absent)",
                        ContentHash.AlgorithmId))
                {
                    Remediation =
                        "Every stored content hash was produced by a different algorithm, so the incremental diff " +
                        "would be meaningless. Delete the state rows and the collection's chunks, then re-ingest.",
                };
            }
        }
    }

    /// <summary>
    /// Whether a run that declared metadata fields left a row of this collection. The column alone
    /// does not say so, because collections share it with their prefix.
    /// </summary>
    public async Task<bool> HasMetadataAsync(string collection, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await connection.ScalarAsync<long>(
                $"""
                 SELECT EXISTS(SELECT 1 FROM "{DocumentTable}" WHERE "collection" = $c AND {_metadataHash} IS NOT NULL)
                 """,
                [new SqliteParameter("$c", collection)],
                cancellationToken).ConfigureAwait(false) != 0;
        }
    }

    /// <summary>Reads one document row, or null.</summary>
    public async Task<IngestionDocumentState?> GetDocumentAsync(
        string collection, string sourceId, string documentId, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var rows = await connection.QueryAsync(
                $"""
                 SELECT "source_id","document_id","content_hash","recipe_hash","size_bytes","modified_utc",
                        "extractor_id","chunk_count","status","error","last_run_id","updated_utc",{_metadataHash}
                 FROM "{DocumentTable}"
                 WHERE "collection" = $c AND "source_id" = $s AND "document_id" = $d
                 """,
                Read,
                [
                    new SqliteParameter("$c", collection),
                    new SqliteParameter("$s", sourceId),
                    new SqliteParameter("$d", documentId),
                ],
                cancellationToken).ConfigureAwait(false);

            return rows.Count == 0 ? null : rows[0];
        }
    }

    /// <summary>Enumerates every state row under one source.</summary>
    public async Task<IReadOnlyList<IngestionDocumentState>> ListDocumentsAsync(
        string collection, string sourceId, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await connection.QueryAsync(
                $"""
                 SELECT "source_id","document_id","content_hash","recipe_hash","size_bytes","modified_utc",
                        "extractor_id","chunk_count","status","error","last_run_id","updated_utc",{_metadataHash}
                 FROM "{DocumentTable}"
                 WHERE "collection" = $c AND "source_id" = $s
                 ORDER BY "document_id"
                 """,
                Read,
                [new SqliteParameter("$c", collection), new SqliteParameter("$s", sourceId)],
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The content hash of every <c>Indexed</c> row in the collection, whatever its source and
    /// recipe. One read, for a run's first document that needs embedding: it is the run's cheap
    /// "could any other document hold these bytes" check, so that a document nobody else holds -
    /// which is nearly all of a first ingest - costs no query per document. It is a FILTER only.
    /// A hit is confirmed by <see cref="FindReuseDonorsAsync"/>, so a row that changed after the
    /// read costs one wasted query, never a wrong reuse.
    /// </summary>
    public async Task<HashSet<ContentHash>> ListIndexedContentHashesAsync(
        string collection, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var rows = await connection.QueryAsync(
                $"""
                 SELECT "content_hash" FROM "{DocumentTable}"
                 WHERE "collection" = $c AND "status" = $st AND "content_hash" IS NOT NULL
                 """,
                reader => ReadHash(reader, 0),
                [
                    new SqliteParameter("$c", collection),
                    new SqliteParameter("$st", IngestionDocumentStatus.Indexed),
                ],
                cancellationToken).ConfigureAwait(false);

            return [.. rows];
        }
    }

    /// <summary>
    /// The rows another document's vectors may be taken from: <c>Indexed</c>, in this collection,
    /// over these exact bytes and under this exact recipe - any source, but never the document
    /// itself. There is no index on <c>content_hash</c> (adding one is a schema migration, and the
    /// state migration's version is part of <c>AddIngestion</c>'s contract), so this rides the
    /// <c>(collection, recipe_hash)</c> index; it only runs after
    /// <see cref="ListIndexedContentHashesAsync"/> has said a match is possible.
    /// </summary>
    public async Task<IReadOnlyList<IngestionDocumentState>> FindReuseDonorsAsync(
        string collection,
        ContentHash contentHash,
        ContentHash recipeHash,
        string sourceId,
        string documentId,
        int limit,
        CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await connection.QueryAsync(
                $"""
                 SELECT "source_id","document_id","content_hash","recipe_hash","size_bytes","modified_utc",
                        "extractor_id","chunk_count","status","error","last_run_id","updated_utc",{_metadataHash}
                 FROM "{DocumentTable}"
                 WHERE "collection" = $c AND "recipe_hash" = $rh AND "content_hash" = $ch AND "status" = $st
                   AND NOT ("source_id" = $s AND "document_id" = $d)
                 ORDER BY "source_id", "document_id"
                 LIMIT $n
                 """,
                Read,
                [
                    new SqliteParameter("$c", collection),
                    Blob("$rh", recipeHash),
                    Blob("$ch", contentHash),
                    new SqliteParameter("$st", IngestionDocumentStatus.Indexed),
                    new SqliteParameter("$s", sourceId),
                    new SqliteParameter("$d", documentId),
                    new SqliteParameter("$n", limit),
                ],
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes one document row, in its own transaction. This is spec 9.5 step d, and it commits
    /// LAST so a torn document is still dirty. A failure here is
    /// <see cref="EdgeErrorCode.IngestionCheckpointWriteFailed"/> (6205) and aborts the run.
    /// </summary>
    public Task UpsertDocumentAsync(
        string collection, IngestionDocumentState row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);

        // Written in the row's own statement, so a row never claims a fingerprint it was not written under.
        var (column, value, update) = _metadataHash == "NULL"
            ? (string.Empty, string.Empty, string.Empty)
            : ($",{_metadataHash}", ",$mh", $"{_metadataHash}=excluded.{_metadataHash},");
        SqliteParameter[] fingerprint = column.Length == 0 ? [] : [Blob("$mh", row.MetadataHash)];

        return _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                await ExecuteAsync(
                    connection,
                    transaction,
                    $"""
                     INSERT INTO "{DocumentTable}"
                       ("collection","source_id","document_id","content_hash","recipe_hash","size_bytes",
                        "modified_utc","extractor_id","chunk_count","status","error","last_run_id","updated_utc"{column})
                     VALUES($c,$s,$d,$ch,$rh,$sz,$mt,$ex,$cc,$st,$er,$lr,$up{value})
                     ON CONFLICT("collection","source_id","document_id") DO UPDATE SET
                       {update}
                       "content_hash"=excluded."content_hash",
                       "recipe_hash"=excluded."recipe_hash",
                       "size_bytes"=excluded."size_bytes",
                       "modified_utc"=excluded."modified_utc",
                       "extractor_id"=excluded."extractor_id",
                       "chunk_count"=excluded."chunk_count",
                       "status"=excluded."status",
                       "error"=excluded."error",
                       "last_run_id"=excluded."last_run_id",
                       "updated_utc"=excluded."updated_utc"
                     """,
                    [
                        new SqliteParameter("$c", collection),
                        new SqliteParameter("$s", row.SourceId),
                        new SqliteParameter("$d", row.DocumentId),
                        Blob("$ch", row.ContentHash),
                        Blob("$rh", row.RecipeHash),
                        Nullable("$sz", row.SizeBytes),
                        Nullable("$mt", Stamp(row.ModifiedUtc)),
                        Nullable("$ex", row.ExtractorId),
                        new SqliteParameter("$cc", row.ChunkCount),
                        new SqliteParameter("$st", row.Status),
                        Nullable("$er", row.Error),
                        Nullable("$lr", row.LastRunId),
                        new SqliteParameter("$up", Stamp(row.UpdatedUtc)!),
                        .. fingerprint,
                    ],
                    ct).ConfigureAwait(false);

                return true;
            },
            cancellationToken);
    }

    /// <summary>Stamps one row's <c>last_run_id</c> — the hash-gate skip path.</summary>
    public Task StampAsync(
        string collection, string sourceId, string documentId, string runId, CancellationToken cancellationToken) =>
        _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
                await ExecuteAsync(
                    connection,
                    transaction,
                    $"""
                     UPDATE "{DocumentTable}" SET "last_run_id" = $r
                     WHERE "collection" = $c AND "source_id" = $s AND "document_id" = $d
                     """,
                    [
                        new SqliteParameter("$r", runId),
                        new SqliteParameter("$c", collection),
                        new SqliteParameter("$s", sourceId),
                        new SqliteParameter("$d", documentId),
                    ],
                    ct).ConfigureAwait(false),
            cancellationToken);

    /// <summary>
    /// <see cref="StampAsync"/> for many rows of one source, in ONE transaction through one
    /// compiled statement. A re-run over an unchanged corpus is nothing but hash-gate skips, and a
    /// write transaction per skip was a commit per document for a run that changed nothing.
    /// </summary>
    public Task<int> StampManyAsync(
        string collection,
        string sourceId,
        IReadOnlyList<string> documentIds,
        string runId,
        CancellationToken cancellationToken) =>
        _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                var command = Command(
                    connection,
                    transaction,
                    $"""
                    UPDATE "{DocumentTable}" SET "last_run_id" = $r
                    WHERE "collection" = $c AND "source_id" = $s AND "document_id" = $d
                    """,
                    [
                        new SqliteParameter("$r", runId),
                        new SqliteParameter("$c", collection),
                        new SqliteParameter("$s", sourceId),
                    ]);
                await using (command.ConfigureAwait(false))
                {
                    var document = command.Parameters.Add("$d", SqliteType.Text);

                    var stamped = 0;
                    foreach (var documentId in documentIds)
                    {
                        document.Value = documentId;
                        stamped += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    return stamped;
                }
            },
            cancellationToken);

    /// <summary>
    /// Deletes one document's state row inside a transaction the CALLER owns, so the row goes or
    /// stays with the chunks it describes. A removal that committed the two separately could stop
    /// between them and leave a row saying <c>Indexed</c> over chunks that no longer exist - which
    /// the hash gate then skips for ever.
    /// </summary>
    public Task<int> DeleteDocumentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string collection,
        string sourceId,
        string documentId,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            transaction,
            $"""
             DELETE FROM "{DocumentTable}"
             WHERE "collection" = $c AND "source_id" = $s AND "document_id" = $d
             """,
            [
                new SqliteParameter("$c", collection),
                new SqliteParameter("$s", sourceId),
                new SqliteParameter("$d", documentId),
            ],
            cancellationToken);

    /// <summary>
    /// Marks one document's row <see cref="IngestionDocumentStatus.InProgress"/>, inside a
    /// transaction the CALLER owns. Every gate then declines the document until a pass that
    /// finishes writes its own checkpoint, so chunks a pass changed and then abandoned are never
    /// vouched for by the row an earlier pass left. A document with no row needs no mark.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is a row and the update left it as it was.</exception>
    public async Task MarkInProgressAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string collection,
        string sourceId,
        string documentId,
        CancellationToken cancellationToken)
    {
        const string Where = """WHERE "collection" = $c AND "source_id" = $s AND "document_id" = $d""";
        var marked = await ExecuteAsync(
            connection,
            transaction,
            $"""UPDATE "{DocumentTable}" SET "status" = $st {Where}""",
            [new SqliteParameter("$st", IngestionDocumentStatus.InProgress), .. Key()],
            cancellationToken).ConfigureAwait(false);

        // Zero is a document with no row, or a row a trigger would not let change.
        if (marked == 0
            && await ScalarAsync<long>(
                connection,
                transaction,
                $"""SELECT COUNT(*) FROM "{DocumentTable}" {Where}""",
                Key(),
                cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new InvalidOperationException("The state row is there and the update did not change it.");
        }

        SqliteParameter[] Key() => [new("$c", collection), new("$s", sourceId), new("$d", documentId)];
    }

    /// <summary>
    /// Documents of one source that have chunks in <paramref name="dataTable"/> and no state row.
    /// A run that stops inside a new document leaves exactly that, and a prune that listed state
    /// rows alone would never see it once the source stopped yielding the document.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListUncheckpointedDocumentsAsync(
        string dataTable, string collection, string sourceId, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await connection.QueryAsync(
                $"""
                 SELECT DISTINCT d."{IngestionColumns.DocumentId}" FROM "{dataTable}" d
                 WHERE d."{IngestionColumns.SourceId}" = $s
                   AND NOT EXISTS (
                     SELECT 1 FROM "{DocumentTable}" r
                     WHERE r."collection" = $c AND r."source_id" = $s
                       AND r."document_id" = d."{IngestionColumns.DocumentId}")
                 """,
                reader => reader.GetString(0),
                [new SqliteParameter("$c", collection), new SqliteParameter("$s", sourceId)],
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes every state row under one source, inside a transaction the caller owns.</summary>
    public Task<int> DeleteSourceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string collection,
        string sourceId,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            transaction,
            $"""DELETE FROM "{DocumentTable}" WHERE "collection" = $c AND "source_id" = $s""",
            [new SqliteParameter("$c", collection), new SqliteParameter("$s", sourceId)],
            cancellationToken);

    internal static EdgeIngestionException Incompatible() =>
        new(EdgeErrorCode.IngestionRecipeChanged,
            "The collection has an unknown or incompatible embedding identity.")
        {
            Remediation = "Use the original generator or rebuild into a new collection with its own migration pair.",
        };

    internal static string IdentityKey(string collection) => "active_embedding:" + collection;

    /// <summary>
    /// Refuses a collection another spelling of its name has claimed. SQLite resolves both to one
    /// table and the state rows tell them apart, so to one spelling every chunk the other indexed
    /// looks like a leftover.
    /// </summary>
    public async Task ThrowIfOtherSpellingAsync(
        SqliteConnection connection, SqliteTransaction transaction, string collection, CancellationToken cancellationToken)
    {
        var key = IdentityKey(collection);
        if (await ScalarAsync(connection, transaction,
            $"""SELECT "key" FROM "{MetaTable}" WHERE "key"=$k COLLATE NOCASE AND "key"<>$k LIMIT 1""",
            [new SqliteParameter("$k", key)], cancellationToken).ConfigureAwait(false) is string other)
        {
            throw new EdgeIngestionException(
                EdgeErrorCode.IngestionRecipeChanged,
                $"Collection '{collection}' is stored as '{other[IdentityKey(string.Empty).Length..]}'. " +
                "SQLite keeps both names in one table.")
            {
                Remediation = "Set IngestionOptions.CollectionName to the stored spelling.",
            };
        }
    }

    // Read the marker and the legacy-data check in one SQLite snapshot.
    public async Task<bool> CanSearchAsync(IngestionRegistration registration, CancellationToken ct)
    {
        var connection = await _database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var state = await connection.ScalarAsync<long>(
                $"""
                 SELECT CASE
                   WHEN EXISTS(SELECT 1 FROM "{MetaTable}" WHERE "key"=$k AND "value"=$v) THEN 1
                   WHEN EXISTS(SELECT 1 FROM "{MetaTable}" WHERE "key"=$k)
                     OR EXISTS(SELECT 1 FROM "{registration.DataTable}")
                     OR EXISTS(SELECT 1 FROM "{registration.VectorTable}") THEN -1
                   ELSE 0 END
                 """,
                [new SqliteParameter("$k", IdentityKey(registration.CollectionName)),
                 new SqliteParameter("$v", registration.EmbeddingIdentity ?? throw Incompatible())],
                ct).ConfigureAwait(false);
            return state < 0 ? throw Incompatible() : state == 1;
        }
    }

    public Task ClaimAsync(IngestionRegistration registration, CancellationToken cancellationToken) =>
        _database.ExecuteInTransactionAsync(async (connection, transaction, ct) =>
        {
            await ClaimAsync(registration, connection, transaction, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken);

    private async Task ClaimAsync(IngestionRegistration registration, SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken ct)
    {
        var collection = registration.CollectionName;
        await ThrowIfOtherSpellingAsync(connection, transaction, collection, ct).ConfigureAwait(false);
        var key = IdentityKey(collection);
        var identity = registration.EmbeddingIdentity ?? throw new EdgeConfigurationException(
            EdgeErrorCode.IngestionOptionsInvalid, "Set ChunkModelProfile.EmbeddingRevision for an external generator.");
        // Claim an empty collection before any window can commit.
        // A different writer can never replace a claim, even if the first run was interrupted.
        var active = await ScalarAsync(connection, transaction,
            $"""SELECT "value" FROM "{MetaTable}" WHERE "key"=$k""",
            [new SqliteParameter("$k", key)], ct).ConfigureAwait(false);
        if (active is null)
        {
            var claimed = await ExecuteAsync(connection, transaction,
                $"""
                 INSERT INTO "{MetaTable}" ("key","value")
                 SELECT $k,$v WHERE NOT EXISTS(SELECT 1 FROM "{registration.DataTable}")
                   AND NOT EXISTS(SELECT 1 FROM "{registration.VectorTable}")
                   AND NOT EXISTS(SELECT 1 FROM "{DocumentTable}" WHERE "collection"=$c)
                 """,
                [new SqliteParameter("$k", key), new SqliteParameter("$v", identity),
                 new SqliteParameter("$c", collection)], ct).ConfigureAwait(false);
            if (claimed != 1)
            {
                throw Incompatible();
            }
        }
        else if (!identity.Equals(active))
        {
            throw Incompatible();
        }
    }

    /// <summary>Inserts the run row at the start of a run.</summary>
    /// <remarks>
    /// <c>started_utc</c> is the only order the run table has - it is <c>WITHOUT ROWID</c> and
    /// keyed on a random id - and "the newest run" is read off it three ways: the latest run, the
    /// history trim, and every row's staleness. Two runs that started on the same tick (a fake
    /// clock in a test, a coarse platform clock) made all three pick between them arbitrarily, so a
    /// complete re-run could report its whole corpus stale. A run that would tie with, or start
    /// before, the newest one already recorded is recorded one tick after it instead.
    /// </remarks>
    public Task BeginRunAsync(
        IngestionRegistration registration, string runId, string sourceId, ContentHash recipeHash, DateTimeOffset startedUtc,
        CancellationToken cancellationToken) =>
        _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                var collection = registration.CollectionName;
                await ClaimAsync(registration, connection, transaction, ct).ConfigureAwait(false);

                // "O" is fixed-width UTC, so the greatest string is the latest instant.
                var newest = await ScalarAsync(
                    connection,
                    transaction,
                    $"""SELECT MAX("started_utc") FROM "{RunTable}" WHERE "collection" = $c""",
                    [new SqliteParameter("$c", collection)],
                    ct).ConfigureAwait(false);

                if (newest is string text
                    && ParseStamp(text) is { } latest
                    && latest >= startedUtc)
                {
                    startedUtc = latest.AddTicks(1);
                }

                return await ExecuteAsync(
                    connection,
                    transaction,
                    $"""
                     INSERT OR REPLACE INTO "{RunTable}"
                       ("run_id","collection","source_id","recipe_hash","started_utc")
                     VALUES($r,$c,$s,$h,$t)
                     """,
                    [
                        new SqliteParameter("$r", runId),
                        new SqliteParameter("$c", collection),
                        new SqliteParameter("$s", sourceId),
                        Blob("$h", recipeHash),
                        new SqliteParameter("$t", Stamp(startedUtc)!),
                    ],
                    ct).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>Finishes the run row and trims history to <paramref name="historyLimit"/>.</summary>
    public Task FinishRunAsync(
        string collection,
        string runId,
        IngestionRunOutcome outcome,
        string? suspendReason,
        int documentsIndexed,
        int chunksAdded,
        int chunksRemoved,
        string? error,
        DateTimeOffset finishedUtc,
        int historyLimit,
        bool retainSourceHeads,
        CancellationToken cancellationToken) =>
        _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                await ExecuteAsync(
                    connection,
                    transaction,
                    $"""
                     UPDATE "{RunTable}" SET
                       "finished_utc" = $f, "outcome" = $o, "suspend_reason" = $sr,
                       "documents_indexed" = $di, "chunks_added" = $ca, "chunks_removed" = $cr, "error" = $e
                     WHERE "run_id" = $r
                     """,
                    [
                        new SqliteParameter("$f", Stamp(finishedUtc)!),
                        new SqliteParameter("$o", outcome.ToString()),
                        Nullable("$sr", suspendReason),
                        new SqliteParameter("$di", documentsIndexed),
                        new SqliteParameter("$ca", chunksAdded),
                        new SqliteParameter("$cr", chunksRemoved),
                        Nullable("$e", error),
                        new SqliteParameter("$r", runId),
                    ],
                    ct).ConfigureAwait(false);

                await ExecuteAsync(
                    connection,
                    transaction,
                    $"""
                     DELETE FROM "{RunTable}"
                     WHERE "collection" = $c AND "run_id" NOT IN (
                       SELECT "run_id" FROM "{RunTable}" WHERE "collection" = $c
                       ORDER BY "started_utc" DESC LIMIT $n)
                     AND ($retain=0 OR "run_id" NOT IN (
                       SELECT "last_run_id" FROM "{DocumentTable}" WHERE "collection"=$c AND "last_run_id" IS NOT NULL))
                     """,
                    [new SqliteParameter("$c", collection), new SqliteParameter("$n", historyLimit),
                     new SqliteParameter("$retain", retainSourceHeads)],
                    ct).ConfigureAwait(false);

                return true;
            },
            cancellationToken);

    /// <summary>The newest run row for one collection, or null.</summary>
    public async Task<IngestionRunSummary?> LatestRunAsync(string collection, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var rows = await connection.QueryAsync(
                $"""
                 SELECT "run_id","outcome","suspend_reason","started_utc"
                 FROM "{RunTable}" WHERE "collection" = $c ORDER BY "started_utc" DESC LIMIT 1
                 """,
                reader => new IngestionRunSummary(
                    reader.GetString(0),
                    reader.IsDBNull(1) || !Enum.TryParse<IngestionRunOutcome>(reader.GetString(1), out var outcome)
                        ? null
                        : outcome,
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    ParseStamp(reader.GetString(3)) ?? default),
                [new SqliteParameter("$c", collection)],
                cancellationToken).ConfigureAwait(false);

            return rows.Count == 0 ? null : rows[0];
        }
    }

    /// <summary>How many run rows the collection currently keeps. For the trim test.</summary>
    public async Task<int> RunCountAsync(string collection, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return (int)await connection.ScalarAsync<long>(
                $"""SELECT COUNT(*) FROM "{RunTable}" WHERE "collection" = $c""",
                [new SqliteParameter("$c", collection)],
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Spec 12's five count keys, in one round trip.
    /// <para>
    /// <paramref name="currentRecipes"/> is a SET rather than one hash because spec 9.2's extractor
    /// fingerprint is per document: one configuration yields one recipe hash per registered
    /// extractor. A row is recipe-stale when its stored hash matches NONE of them, which is exactly
    /// the population a recipe bump dirtied — comparing against a single hash would report every
    /// PDF stale in a Markdown-and-PDF corpus.
    /// </para>
    /// <para>
    /// Stale is counted per SOURCE for the same kind of reason. A run stamps only the rows of the
    /// source it ran over, so each row is compared against the newest run of its own source: held
    /// against the collection's newest run, every document of every other source feeding the
    /// collection read as stale the moment one of them was ingested. A source with no run left in
    /// the history table - never run, or trimmed out by <c>RunHistoryLimit</c> - has all of its
    /// rows counted, which is what "nothing recent has confirmed these" means.
    /// </para>
    /// </summary>
    public async Task<IngestionStateCounts> CountAsync(
        string collection,
        IReadOnlyList<ContentHash> currentRecipes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentRecipes);

        var parameters = new List<SqliteParameter>
        {
            new("$c", collection),
            new("$indexed", IngestionDocumentStatus.Indexed),
            new("$failed", IngestionDocumentStatus.Failed),
            new("$notext", IngestionDocumentStatus.NoTextLayer),
        };

        var names = new string[currentRecipes.Count];
        for (var i = 0; i < currentRecipes.Count; i++)
        {
            names[i] = "$r" + i.ToString(CultureInfo.InvariantCulture);
            parameters.Add(Blob(names[i], currentRecipes[i]));
        }

        var staleClause = names.Length == 0
            ? "1"
            : $"""CASE WHEN (d."status" = $failed AND d."chunk_count" > 0) OR d."recipe_hash" IS NULL OR d."recipe_hash" NOT IN ({string.Join(",", names)}) THEN 1 ELSE 0 END""";

        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            // IS NOT rather than <>: a source with no run row makes the subquery NULL, and NULL
            // must count the row rather than drop out of the comparison.
            var rows = await connection.QueryAsync(
                $"""
                 SELECT
                   COUNT(*),
                   SUM(CASE WHEN d."status" = $indexed THEN 1 ELSE 0 END),
                   SUM(CASE WHEN d."status" = $failed THEN 1 ELSE 0 END),
                   SUM(CASE WHEN d."status" = $notext THEN 1 ELSE 0 END),
                   SUM(CASE WHEN d."last_run_id" IS NULL OR d."last_run_id" IS NOT (
                         SELECT r."run_id" FROM "{RunTable}" r
                         WHERE r."collection" = $c AND r."source_id" = d."source_id"
                         ORDER BY r."started_utc" DESC LIMIT 1) THEN 1 ELSE 0 END),
                   SUM({staleClause})
                 FROM "{DocumentTable}" d WHERE d."collection" = $c
                 """,
                reader => new IngestionStateCounts(
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                    reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                    reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                    reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                    reader.IsDBNull(5) ? 0 : reader.GetInt32(5)),
                parameters,
                cancellationToken).ConfigureAwait(false);

            return rows.Count == 0 ? new IngestionStateCounts(0, 0, 0, 0, 0, 0) : rows[0];
        }
    }

    /// <summary>Rows in the collection's data table.</summary>
    public async Task<long> ChunkCountAsync(string dataTable, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await connection.ScalarAsync<long>(
                $"""SELECT COUNT(*) FROM "{dataTable}" """, parameters: null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string?> MetaAsync(
        SqliteConnection connection, string key, CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync(
            $"""SELECT "value" FROM "{MetaTable}" WHERE "key" = $k""",
            reader => reader.GetString(0),
            [new SqliteParameter("$k", key)],
            cancellationToken).ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    private static IngestionDocumentState Read(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        ReadHash(reader, 2),
        ReadHash(reader, 3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4),
        reader.IsDBNull(5) ? null : ParseStamp(reader.GetString(5)),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.GetInt32(7),
        reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        ParseStamp(reader.GetString(11)) ?? default,
        ReadHash(reader, 12));

    private static ContentHash ReadHash(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return ContentHash.Zero;
        }

        var blob = (byte[])reader.GetValue(ordinal);
        return ContentHash.FromBlob(blob);
    }

    private static SqliteParameter Blob(string name, ContentHash hash) =>
        hash.IsZero
            ? new SqliteParameter(name, DBNull.Value)
            : new SqliteParameter(name, hash.ToBlob());

    private static SqliteParameter Nullable(string name, object? value) =>
        new(name, value ?? DBNull.Value);

    private static string? Stamp(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseStamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
}
