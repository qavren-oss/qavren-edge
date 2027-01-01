using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// Spec 10.1's sequential stages, in one class:
/// <c>enumerate → [size gate] → hash → [hash gate] → extract → chunk → hash chunks → diff →
/// embed+upsert (windowed) → delete → repair → state row</c>. No channels, no parallel stages.
/// </summary>
internal sealed class IngestionRunner
{
    private const string SuspendCallerStop = "caller:stop";

    /// <summary>How many skipped documents' stamps are written per transaction.</summary>
    internal const int StampBatchSize = 128;

    // The skips this run has stamped that the state table has not seen yet. A run over an unchanged
    // corpus is nothing BUT skips, and a write transaction for each was a commit per document for
    // a run that changed nothing. The stamp only feeds staleDocuments - pruning goes by the run's
    // own set of live ids - so it can wait for a batch, as long as the batch is always written
    // before the run row is finished.
    private readonly List<string> _pendingStamps = [];
    private (string Collection, string SourceId, string RunId)? _stampTarget;

    /// <summary>How many same-bytes, same-recipe rows one document tries before it embeds instead.</summary>
    private const int MaxReuseCandidates = 4;

    private readonly IngestionRegistration _registration;
    private readonly IngestionStateStore _state;
    private readonly IEdgeDatabase _database;
    private readonly ChunkWriter _writer;
    private readonly IIngestionThrottle _throttle;
    private readonly DocumentExtractorRegistry _extractors;
    private readonly IngestionRunControl _control;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly string _dataTable;
    private readonly int _dimensions;
    private readonly IngestionMetadataField[] _metadataFields;
    private readonly bool _access;

    public IngestionRunner(
        IngestionRegistration registration,
        IngestionStateStore state,
        IEdgeDatabase database,
        ChunkWriter writer,
        IIngestionThrottle throttle,
        DocumentExtractorRegistry extractors,
        IngestionRunControl control,
        TimeProvider timeProvider,
        ILogger logger,
        string dataTable)
    {
        _registration = registration;
        _state = state;
        _database = database;
        _writer = writer;
        _throttle = throttle;
        _extractors = extractors;
        _control = control;
        _time = timeProvider;
        _logger = logger;
        _dataTable = dataTable;
        _metadataFields = [.. registration.Options.MetadataFields];
        _access = _metadataFields.Any(f => f.Kind == IngestionMetadataKind.Access);

        // The width the collection was created with, which a reused vector must have. The
        // definition is the one the pipeline opened the collection with.
        _dimensions = registration.Definition.Properties
            .OfType<Microsoft.Extensions.VectorData.VectorStoreVectorProperty>()
            .Select(p => p.Dimensions)
            .FirstOrDefault();
    }

    /// <summary>
    /// The most recent progress, or null between runs. It lives on the registration so spec 12's
    /// three <c>activeRun*</c> keys can read it from a synchronous <c>Describe()</c>.
    /// </summary>
    public IngestionProgress? Current
    {
        get => _registration.ActiveProgress;
        private set => _registration.ActiveProgress = value;
    }

    /// <summary>
    /// Mints a run id. The pipeline calls this before it closes the concurrency gate, so
    /// <see cref="EdgeErrorCode.IngestionRunAlreadyActive"/> (6008) can name the run that is
    /// actually active rather than a placeholder.
    /// </summary>
    public static string NewRunId() => Guid.NewGuid().ToString("N");

    public async Task<IngestionRunResult> RunAsync(
        IngestionSource source, IngestionRunOptions options, string runId, CancellationToken cancellationToken)
    {
        var opts = _registration.Options;

        // The extractor-INDEPENDENT baseline. Every document composes its own recipe from this one
        // by substituting the SELECTED extractor's fingerprint (spec 9.2), and it is that
        // per-document hash that is written to and compared against recipe_hash.
        var recipe = _registration.Recipe
            ?? throw new EdgeIngestionException(
                EdgeErrorCode.TokenCounterMissing,
                "The ingestion recipe has not been frozen. The order-400 startup task did not run.")
            {
                Remediation = "Start the Qavren.Edge host (EdgeHost/AddEdge) before calling RunAsync.",
            };

        var startedUtc = _time.GetUtcNow();
        var startTimestamp = _time.GetTimestamp();
        var counters = new RunCounters();
        var documents = new List<IngestionDocumentResult>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = new List<string>();

        var budget = options.Budget ?? IngestionBudget.Unlimited;
        var deleteMissing = options.DeleteMissing ?? opts.DeleteMissingDocuments;
        var configuredBatch = options.WriteBatchSize ?? opts.WriteBatchSize;
        var failFast = options.FailFast || !opts.ContinueOnDocumentError;

        // What every document and every gate of this run reads, built once. It lives exactly as
        // long as the run, so none of it is reset by hand.
        var scope = new RunScope(runId, recipe, options, configuredBatch, budget, counters, startTimestamp);

        var outcome = IngestionRunOutcome.Completed;
        string? suspendReason = null;
        IngestionFailure? runFailure = null;
        var consecutiveErrors = 0;
        var lastProgress = startTimestamp;

        var filter = options.Filter;
        await _state.VerifyAsync(cancellationToken).ConfigureAwait(false);

        // Also without a declared field: the collection may have an access field on record.
        await IngestionMetadataMigration.VerifyAsync(_database, _state, _dataTable, _metadataFields, cancellationToken)
            .ConfigureAwait(false);

        if (opts.StrictRecipe && await _state.CanSearchAsync(_registration, cancellationToken).ConfigureAwait(false))
        {
            // A source can be one-shot. Buffer only handles, never content, before any mutation.
            var pending = new List<DocumentSourceItem>();
            await foreach (var arrived in Enumerate(source, unreadable, cancellationToken).ConfigureAwait(false))
            {
                // The host may change its dictionary once it has yielded, so nothing below reads it.
                var item = ItemsIngestionSource.Detach(arrived, _metadataFields.Select(f => f.Name));
                DocumentIdEncoding.ThrowIfInvalid(item.DocumentId);
                liveIds.Add(item.DocumentId);
                if (filter is not null && !filter(item))
                {
                    continue;
                }

                var prior = await _state.GetDocumentAsync(opts.CollectionName, source.Id, item.DocumentId, cancellationToken)
                    .ConfigureAwait(false);
                if (prior is not null && !prior.RecipeHash.IsZero)
                {
                    var current = DocumentRecipe(item, recipe, out _, out _);
                    if (prior.RecipeHash != current.HashValue)
                    {
                        throw new EdgeIngestionException(EdgeErrorCode.IngestionRecipeChanged,
                            $"Stored recipe {prior.RecipeHash.ToHex()} differs from the current recipe {current.Hash}.")
                        {
                            RunId = runId,
                            SourceId = source.Id,
                            DocumentId = item.DocumentId,
                            Remediation = "Restore the prior recipe or clear StrictRecipe to re-index in the same space.",
                        };
                    }
                }

                pending.Add(item);
            }

            source = IngestionSource.Items(pending, source.Id);
            filter = null;
        }

        await _state.BeginRunAsync(
            _registration, runId, source.Id, recipe.HashValue, startedUtc, cancellationToken)
            .ConfigureAwait(false);

        _control.BeginRun();
        IngestionLog.RunStarted(_logger, runId, source.Id, opts.CollectionName);

        try
        {
            await foreach (var arrived in Enumerate(source, unreadable, cancellationToken).ConfigureAwait(false))
            {
                // Before anything of the host's runs - progress, throttle, filter: it may change its
                // dictionary once it has yielded, so nothing below reads it.
                var item = Freeze(arrived);
                Report(IngestionStage.Enumerating, currentDocumentId: null, force: false);

                var gate = await AwaitGateAsync(scope, documentBoundary: true, cancellationToken)
                    .ConfigureAwait(false);
                if (gate.Stop)
                {
                    outcome = gate.Outcome;
                    suspendReason = gate.Reason;
                    break;
                }

                DocumentIdEncoding.ThrowIfInvalid(item.DocumentId);
                // Live BEFORE the filter. Pruning deletes what is no longer in the source, and a
                // document the filter passed over this run is still in it: with the filter applied
                // first, "only what changed since last sync" deleted every older document's chunks
                // at the end of a completed run.
                liveIds.Add(item.DocumentId);

                if (filter is not null && !filter(item))
                {
                    continue;
                }

                counters.DocumentsSeen++;

                if (!seenIds.Add(item.DocumentId))
                {
                    // 6054. Duplicate detection belongs to the RUNNER, not to any source: Items
                    // takes a consumer-supplied enumerable SP3 does not control, and Folder can
                    // legitimately produce the same id twice under overlapping patterns. The
                    // second occurrence never reaches the extractor, so the first document's
                    // chunks stay intact.
                    var duplicate = new IngestionFailure(
                        EdgeErrorCode.IngestionDuplicateDocumentId,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Document id '{0}' was yielded more than once by source '{1}' in run {2}.",
                            item.DocumentId,
                            source.Id,
                            runId),
                        ExtractorId: null,
                        "Document ids must be unique within a source. Check for overlapping search patterns.");

                    counters.DocumentsFailed++;
                    documents.Add(new IngestionDocumentResult(
                        item.DocumentId, IngestionDocumentOutcome.Failed, null, 0, 0, 0, 0, 0, TimeSpan.Zero, duplicate));
                    IngestionLog.DocumentFailed(
                        _logger, item.DocumentId, duplicate.Code, duplicate.Message, null);
                    continue;
                }

                DocumentRun documentRun;
                try
                {
                    documentRun = await ProcessDocumentAsync(source, item, scope, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (EdgeIngestionException ex) when (ex.Code is EdgeErrorCode.IngestionRecipeChanged)
                {
                    // A run-tier fault by construction: a recipe change dirties the whole corpus,
                    // so failing one document and continuing would leave a collection half in each
                    // recipe, which is the exact condition StrictRecipe exists to refuse.
                    throw;
                }
                catch (EdgeIngestionException ex) when (ex.Code is EdgeErrorCode.IngestionEmbeddingFailed)
                {
                    outcome = IngestionRunOutcome.Suspended;
                    suspendReason = "embed:failed";
                    runFailure = Failure(ex);
                    break;
                }
                catch (EdgeIngestionException ex) when (ex.Code is EdgeErrorCode.IngestionCheckpointWriteFailed)
                {
                    // An unwritten checkpoint means the next run redoes work it believes is done.
                    outcome = IngestionRunOutcome.Failed;
                    runFailure = Failure(ex);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The second half of the filter: an OperationCanceledException with the run's
                    // own token untouched is somebody else's timeout - an HttpClient inside a cloud
                    // embedder or a consumer's OpenAsync - and it fails this document, not the run.
                    var failure = Failure(ex);
                    documentRun = DocumentRun.Failed(item.DocumentId, failure, TimeSpan.Zero);
                    IngestionLog.DocumentFailed(_logger, item.DocumentId, failure.Code, failure.Message, ex);

                    if (failFast)
                    {
                        throw;
                    }

                    counters.DocumentsFailed++;
                    documents.Add(documentRun.Result);
                    consecutiveErrors++;
                    if (consecutiveErrors >= opts.AbortAfterConsecutiveErrors)
                    {
                        throw new EdgeIngestionException(
                            EdgeErrorCode.IngestionRunAborted,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Run {0} aborted after {1} consecutive document failures.",
                                runId,
                                consecutiveErrors),
                            ex)
                        {
                            RunId = runId,
                            SourceId = source.Id,
                            Remediation =
                                "Something systemic is failing, not one document. Raise " +
                                "IngestionOptions.AbortAfterConsecutiveErrors only once you know what.",
                        };
                    }

                    Report(IngestionStage.Enumerating, item.DocumentId, force: true);
                    continue;
                }

                if (documentRun.Abandoned)
                {
                    outcome = IngestionRunOutcome.Suspended;
                    suspendReason = documentRun.SuspendReason;
                    break;
                }

                counters.Apply(documentRun.Result);
                documents.Add(documentRun.Result);

                // Between documents, never inside one: a failed write here is the run's failure,
                // not the next document's.
                if (_pendingStamps.Count >= StampBatchSize)
                {
                    await FlushStampsAsync(cancellationToken).ConfigureAwait(false);
                }

                // A document over the size ceiling is a verdict on that document, not evidence that
                // something systemic is failing: twenty videos in a folder are twenty videos. It
                // neither extends a run of failures nor ends one.
                if (documentRun.CountsTowardAbort)
                {
                    consecutiveErrors = documentRun.Result.Outcome is IngestionDocumentOutcome.Failed
                        ? consecutiveErrors + 1
                        : 0;
                }

                if (documentRun.Result.Outcome is IngestionDocumentOutcome.Failed)
                {
                    if (failFast && documentRun.Thrown is { } original)
                    {
                        // Throw(), not "throw original": the stack that says where the extractor
                        // failed is the whole reason FailFast rethrows the original.
                        ExceptionDispatchInfo.Throw(original);
                    }

                    if (documentRun.CountsTowardAbort && consecutiveErrors >= opts.AbortAfterConsecutiveErrors)
                    {
                        throw new EdgeIngestionException(
                            EdgeErrorCode.IngestionRunAborted,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Run {0} aborted after {1} consecutive document failures.",
                                runId,
                                consecutiveErrors),
                            documentRun.Thrown)
                        {
                            RunId = runId,
                            SourceId = source.Id,
                        };
                    }
                }

                Report(IngestionStage.Enumerating, item.DocumentId, force: true);
            }

            if (outcome is IngestionRunOutcome.Completed && deleteMissing)
            {
                // Spec 9.6: pruning is skipped entirely on a Suspended, Cancelled or Failed run. A
                // partial enumeration is not evidence a document is gone.
                Report(IngestionStage.Pruning, currentDocumentId: null, force: true);
                counters.DocumentsRemoved += await PruneAsync(
                    source.Id, liveIds, unreadable, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = IngestionRunOutcome.Cancelled;
            suspendReason = SuspendCallerStop;
            if (options.ThrowOnCancellation)
            {
                _control.EndRun();
                await FinishAsync(
                    runId, outcome, suspendReason, counters, startTimestamp, error: null,
                    cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception ex)
        {
            outcome = IngestionRunOutcome.Failed;
            runFailure = Failure(ex);
            IngestionLog.RunFailed(_logger, runId, ex.Message, ex);
            if (failFast || ex is EdgeIngestionException { Code: EdgeErrorCode.IngestionRecipeChanged or EdgeErrorCode.IngestionRunAborted })
            {
                _control.EndRun();
                Current = null;
                await FinishAsync(
                    runId, outcome, suspendReason, counters, startTimestamp, ex.Message, CancellationToken.None)
                    .ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _control.EndRun();

            // Spec 12's activeRun* keys read this off the registration, so it has to be cleared on
            // EVERY exit - including the two that rethrow - or a faulted run stays "active" in
            // diagnostics forever.
            Current = null;
        }

        if (outcome is IngestionRunOutcome.Suspended)
        {
            IngestionLog.RunSuspended(_logger, runId, suspendReason ?? "unknown");
        }
        else if (outcome is IngestionRunOutcome.Completed)
        {
            IngestionLog.RunCompleted(
                _logger,
                runId,
                counters.DocumentsIndexed,
                counters.DocumentsSkipped,
                counters.DocumentsFailed,
                counters.ChunksAdded);
        }

        await FinishAsync(
            runId, outcome, suspendReason, counters, startTimestamp, runFailure?.Message, CancellationToken.None)
            .ConfigureAwait(false);

        Current = null;

        // Spec 13.3: cancellation surfaces as an OUTCOME, with no exception, because a cancelled
        // run carries counters a caller wants to read and an OperationCanceledException throws them
        // away. ThrowOnCancellation opts back in - after the run row is finished, so the state on
        // disk is the same either way.
        if (outcome is IngestionRunOutcome.Cancelled && options.ThrowOnCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(
                "The ingestion run was stopped by RequestStop and IngestionRunOptions.ThrowOnCancellation is set.");
        }

        return new IngestionRunResult(
            runId,
            opts.CollectionName,
            source.Id,
            outcome,
            suspendReason,
            counters.DocumentsSeen,
            counters.DocumentsSkipped,
            counters.DocumentsIndexed,
            counters.DocumentsRemoved,
            counters.DocumentsFailed,
            counters.ChunksAdded,
            counters.ChunksRemoved,
            counters.ChunksUnchanged,
            counters.ChunksRepaired,
            counters.TokensEmbedded,
            counters.EmbedCalls,
            _time.GetElapsedTime(startTimestamp),
            recipe.Hash,
            documents,
            runFailure);

        void Report(IngestionStage stage, string? currentDocumentId, bool force)
        {
            var progress = new IngestionProgress(
                runId,
                stage,
                counters.DocumentsSeen,
                counters.DocumentsIndexed,
                counters.DocumentsSkipped,
                counters.DocumentsFailed,
                counters.ChunksAdded,
                counters.ChunksRemoved,
                currentDocumentId,
                CurrentPage: null,
                _control.ApplyShrink(configuredBatch));

            Current = progress;

            // At most once per 100 ms PLUS once per document boundary - never per chunk. A
            // ten-thousand-chunk corpus would otherwise marshal ten thousand callbacks onto a UI
            // thread to report something whose unit of meaning is the document.
            var elapsed = _time.GetElapsedTime(lastProgress);
            if (!force && elapsed < TimeSpan.FromMilliseconds(100))
            {
                return;
            }

            lastProgress = _time.GetTimestamp();
            options.Progress?.Report(progress);
        }
    }

    /// <summary>
    /// Spec 9.6's explicit sweep: a full enumeration with no write phase, for the consumer who only
    /// ever runs under a <c>MaxDuration</c> budget and therefore never prunes.
    /// </summary>
    public async Task<int> PruneAsync(IngestionSource source, CancellationToken cancellationToken)
    {
        // An emptied collection has no chunk or claim of this spelling for the next check to refuse on.
        await _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                await _state.ThrowIfOtherSpellingAsync(connection, transaction, _registration.CollectionName, ct)
                    .ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);

        // The sweep takes chunks no state row accounts for. Without this collection's own claim that
        // is every chunk in the table.
        await _state.CanSearchAsync(_registration, cancellationToken).ConfigureAwait(false);

        var live = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = new List<string>();
        await foreach (var item in Enumerate(source, unreadable, cancellationToken).ConfigureAwait(false))
        {
            DocumentIdEncoding.ThrowIfInvalid(item.DocumentId);
            live.Add(item.DocumentId);
        }

        return await PruneAsync(source.Id, live, unreadable, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The source's items. A folder source also says which sub-directories it did not enter: each
    /// is logged, and the id prefix of one it could not READ is added to
    /// <paramref name="unreadable"/> so the sweep leaves the documents under it alone. A directory
    /// that is a link is logged and nothing more - it is no longer part of the source, and what
    /// was indexed through it is swept like anything else the source stopped yielding.
    /// </summary>
    private IAsyncEnumerable<DocumentSourceItem> Enumerate(
        IngestionSource source, List<string> unreadable, CancellationToken cancellationToken)
    {
        if (source is not FolderIngestionSource folder)
        {
            return source.EnumerateAsync(cancellationToken);
        }

        return folder.EnumerateAsync(
            skipped =>
            {
                if (skipped.Error is { } error)
                {
                    unreadable.Add(skipped.DocumentIdPrefix);
                    IngestionLog.SourceDirectoryUnreadable(_logger, source.Id, skipped.Path, error.GetType().Name);
                }
                else
                {
                    IngestionLog.SourceLinkNotFollowed(_logger, source.Id, skipped.Path);
                }
            },
            cancellationToken);
    }

    /// <summary>
    /// Every chunk and every state row under one source, in ONE transaction. The chunks and the
    /// rows live in the same database - every direct read and write in this class already depends
    /// on that - so there is no reason for a removal to be able to stop between them.
    /// </summary>
    /// <returns>The number of documents that had a state row.</returns>
    public Task<int> RemoveSourceAsync(string sourceId, CancellationToken cancellationToken) =>
        _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                await _state.ThrowIfOtherSpellingAsync(connection, transaction, _registration.CollectionName, ct)
                    .ConfigureAwait(false);
                await _writer.DeleteSourceChunksAsync(connection, transaction, sourceId, ct).ConfigureAwait(false);
                return await _state.DeleteSourceAsync(
                    connection, transaction, _registration.CollectionName, sourceId, ct).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>One document's chunks and its state row, in one transaction.</summary>
    /// <returns>1 when the document had a state row, 0 otherwise.</returns>
    public Task<int> RemoveDocumentAsync(
        string sourceId, string documentId, CancellationToken cancellationToken) =>
        _database.ExecuteInTransactionAsync(
            async (connection, transaction, ct) =>
            {
                await _state.ThrowIfOtherSpellingAsync(connection, transaction, _registration.CollectionName, ct)
                    .ConfigureAwait(false);
                await _writer.DeleteDocumentChunksAsync(connection, transaction, sourceId, documentId, ct)
                    .ConfigureAwait(false);
                return await _state.DeleteDocumentAsync(
                    connection, transaction, _registration.CollectionName, sourceId, documentId, ct)
                    .ConfigureAwait(false);
            },
            cancellationToken);

    private async Task<int> PruneAsync(
        string sourceId, HashSet<string> live, List<string> unreadable, CancellationToken cancellationToken)
    {
        var rows = await _state.ListDocumentsAsync(
            _registration.CollectionName, sourceId, cancellationToken).ConfigureAwait(false);

        // And the documents with chunks and no row, which a run that stopped inside a new document
        // leaves by design. Listing rows alone kept those chunks searchable for ever once the
        // source stopped yielding the document.
        var uncheckpointed = await _state.ListUncheckpointedDocumentsAsync(
            _dataTable, _registration.CollectionName, sourceId, cancellationToken).ConfigureAwait(false);

        var pruned = 0;
        foreach (var documentId in rows.Select(r => r.DocumentId).Concat(uncheckpointed))
        {
            if (live.Contains(documentId))
            {
                continue;
            }

            // Not yielded - but from under a directory this enumeration could not list. Spec 9.6:
            // a partial enumeration is not evidence a document is gone, and a permission that came
            // and went must not cost a folder its index.
            if (unreadable.Exists(prefix => documentId.StartsWith(prefix, StringComparison.Ordinal)))
            {
                continue;
            }

            // One transaction per document: a sweep that stops half way leaves whole documents for
            // the next one, never a state row over chunks that are gone.
            await RemoveDocumentAsync(sourceId, documentId, cancellationToken).ConfigureAwait(false);
            pruned++;
        }

        if (pruned != 0)
        {
            IngestionLog.StaleDocumentsPruned(_logger, sourceId, pruned);
        }

        return pruned;
    }

    internal IngestionRecipe DocumentRecipe(
        DocumentSourceItem item, IngestionRecipe baseline, out IDocumentExtractor? extractor, out IChunker? chunker)
    {
        if (!_extractors.TryResolve(item, out extractor))
        {
            chunker = null;
            return RecipeComposition.WithExtractor(baseline, RecipeComposition.NoExtractor);
        }

        // Route on the extractor's advertised input. Its output media type is only known after both skip gates.
        var media = extractor.MediaTypes.FirstOrDefault(m => m.Equals(item.MediaType, StringComparison.OrdinalIgnoreCase))
            ?? (extractor.MediaTypes.Count > 0 ? extractor.MediaTypes[0] : IngestionMediaTypes.Unknown);
        chunker = _registration.Chunkers.Resolve(baseline.ChunkerId, media, _logger);
        return RecipeComposition.ForRoute(baseline, extractor, chunker, _registration.Options.Extraction.NormalizeText);
    }

    private async Task<DocumentRun> ProcessDocumentAsync(
        IngestionSource source,
        DocumentSourceItem item,
        RunScope scope,
        CancellationToken cancellationToken)
    {
        var runId = scope.RunId;
        var options = scope.Options;
        var counters = scope.Counters;
        var opts = _registration.Options;
        var collection = opts.CollectionName;
        var started = _time.GetTimestamp();

        // ---- Selected metadata, ahead of everything a consumer supplies - extractor selection
        // included, because a CanExtract that throws must not leave an old access value standing.
        // The item was frozen as it arrived, so the rows written below, the fingerprint that vouches
        // for them and the extractor all see the same values even if the host's dictionary changes
        // meanwhile. The fingerprint covers what the HOST supplied, which is known before the
        // file is opened, so it is compared ahead of every skip. A row written under another
        // fingerprint takes the host's values now, and so an access restriction holds whatever a
        // gate, the extractor or the embedder below does with the document.

        // Values that could not be read are, for an access field, values that are not there.
        var read = ReadHostMetadata(item);
        if (!_access)
        {
            read.Fault?.Throw();
        }

        var host = read.Values;
        var metadataHash = read.Fault is null ? MetadataHash(host) : default;
        IngestionDocumentState? stored;
        bool metadataCurrent;
        EdgeIngestionException? invalid;
        int removed;
        try
        {
            stored = await _state.GetDocumentAsync(
                collection, source.Id, item.DocumentId, cancellationToken).ConfigureAwait(false);
            (metadataCurrent, invalid, removed) = await ApplyHostMetadataAsync(
                source.Id, item.DocumentId, stored, read, metadataHash, counters, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (_access && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            // The chunks still carry the value the host withdrew. One failed document in a completed
            // run would hide that, so the run fails.
            throw CheckpointFailed(
                "The access values of document '{0}' could not be applied to its stored chunks.",
                source.Id, item.DocumentId, runId, ex);
        }

        if (invalid is not null)
        {
            return await RecordFailureAsync(
                item, source.Id, runId, stored: null, Failure(invalid), started, cancellationToken, invalid,
                metadataHash: metadataHash, removed: removed)
                .ConfigureAwait(false);
        }

        // ---- Extractor selection comes before the gates, because spec 9.2's ExtractorFingerprint
        // is the SELECTED extractor's and both the timestamp gate and the hash gate compare against
        // the recipe hash. Resolution is pure item metadata - media type, extension, CanExtract -
        // so it opens nothing and costs nothing. A document no extractor accepts gets its own
        // recipe, so registering an extractor for it later retries it automatically.
        var documentRecipe = DocumentRecipe(item, scope.Recipe, out var extractor, out var selected);

        // ---- Size gate, enforcement point 1: the source declared a size, so the file is never
        // opened at all (spec 9.1).
        if (item.SizeBytes is { } declared && declared > opts.MaxDocumentBytes)
        {
            // The message carries the declared size and the ceiling, so a row that already says
            // exactly this has nothing new to be told: the same file against the same ceiling.
            var tooLarge = TooLarge(item, declared, opts.MaxDocumentBytes);
            if (!options.Force && Remembers(stored, tooLarge))
            {
                return await SkipRememberedAsync(collection, source.Id, item, runId, stored!, "size", started, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await RecordTooLargeAsync(item, source.Id, runId, stored, tooLarge, started, metadataHash, cancellationToken)
                .ConfigureAwait(false);
        }

        // ---- Remembered verdicts. Two outcomes are settled by something hashing the file again
        // cannot change - the counted read ran into the ceiling, or no extractor accepts the
        // document and nothing of it is indexed - so while the source declares the size and time
        // they were reached at, the file is not opened. This is the timestamp gate's evidence, and
        // it is good enough here for the reason it is not good enough for an indexed document: a
        // wrong "unchanged" leaves no stale chunk behind, only a verdict that was already true.
        // An unsupported document that still carries chunks is NOT in this set, because whether
        // those chunks are still true is exactly what the hash decides.
        if (!options.Force
            && stored is not null
            && item.SizeBytes is not null
            && item.LastModifiedUtc is not null
            && stored.SizeBytes == item.SizeBytes
            && stored.ModifiedUtc == item.LastModifiedUtc)
        {
            // Status first: the message is only worth composing for a row that failed.
            if (stored.Status == IngestionDocumentStatus.Failed
                && Remembers(stored, TooLarge(item, null, opts.MaxDocumentBytes)))
            {
                return await SkipRememberedAsync(collection, source.Id, item, runId, stored, "size", started, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (extractor is null
                && stored.Status == IngestionDocumentStatus.Unsupported
                && stored.ChunkCount == 0
                && stored.RecipeHash == documentRecipe.HashValue)
            {
                return await SkipRememberedAsync(collection, source.Id, item, runId, stored, "unsupported", started, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // ---- Timestamp gate (spec 9.4 step 1). Off by default: matching size and mtime is not
        // evidence a file is unchanged.
        if (!options.Force
            && opts.SkipUnchangedByTimestamp
            && stored is not null

            // Both present, not merely equal: a source that declares neither is null == null on
            // both lines, and that skipped its documents for ever whatever happened to their bytes.
            && item.SizeBytes is not null
            && item.LastModifiedUtc is not null
            && stored.SizeBytes == item.SizeBytes
            && stored.ModifiedUtc == item.LastModifiedUtc
            && stored.RecipeHash == documentRecipe.HashValue
            && metadataCurrent
            && IngestionDocumentStatus.IsTerminal(stored.Status, stored.ChunkCount))
        {
            StampLater(collection, source.Id, item.DocumentId, runId);
            IngestionLog.DocumentSkipped(_logger, item.DocumentId, "timestamp");
            return DocumentRun.Skipped(item.DocumentId, stored.ExtractorId, _time.GetElapsedTime(started));
        }

        // ---- Hash pass: OpenAsync call ONE of two.
        ContentHash? contentHash;
        var hashStream = await SourceStream.OpenSeekableAsync(
            item, opts.Extraction, source.Id, cancellationToken).ConfigureAwait(false);
        await using (hashStream.ConfigureAwait(false))
        {
            contentHash = await ContentHash.OfStreamAsync(
                hashStream, opts.MaxDocumentBytes, SourceStream.BufferSize, cancellationToken).ConfigureAwait(false);
        }

        // ---- Size gate, enforcement point 2: the counted read hit the ceiling. Recorded Failed
        // with NO content hash, because the hash of a truncated read would be a lie and storing it
        // would make a later shrink of the file look unchanged.
        if (contentHash is not { } hash)
        {
            return await RecordTooLargeAsync(
                item, source.Id, runId, stored, TooLarge(item, null, opts.MaxDocumentBytes),
                started, metadataHash, cancellationToken).ConfigureAwait(false);
        }

        // ---- Hash gate (spec 9.4 step 2).
        if (!options.Force
            && stored is not null
            && (_registration.CheckSpace is null || stored.Status != IngestionDocumentStatus.Failed)
            && stored.ContentHash == hash
            && stored.RecipeHash == documentRecipe.HashValue
            && metadataCurrent
            && IngestionDocumentStatus.IsTerminal(stored.Status, stored.ChunkCount))
        {
            StampLater(collection, source.Id, item.DocumentId, runId);
            IngestionLog.DocumentSkipped(_logger, item.DocumentId, "hash");
            return DocumentRun.Skipped(item.DocumentId, stored.ExtractorId, _time.GetElapsedTime(started));
        }

        // Strict mode checked the source before BeginRunAsync.
        var recipeDrifted = false;
        if (stored is not null && !stored.RecipeHash.IsZero && stored.RecipeHash != documentRecipe.HashValue)
        {
            recipeDrifted = true;
            if (!scope.RecipeDriftLogged)
            {
                scope.RecipeDriftLogged = true;
                IngestionLog.RecipeChanged(_logger, stored.RecipeHash.ToHex(), documentRecipe.Hash);
            }
        }

        // ---- Extractor selection.
        if (extractor is null)
        {
            var failure = _extractors.NotFound(item);
            IngestionLog.DocumentUnsupported(_logger, item.DocumentId, item.MediaType);

            // Chunks an earlier run wrote, when an extractor for this type was still registered.
            // If the bytes are the ones those chunks came from they are still true, and keeping
            // them makes re-registering the extractor free. If the bytes have changed they describe
            // a document that no longer exists, and nothing would ever replace them. A row a pass
            // stopped under does not say which bytes its chunks came from.
            var bytesUnchanged = stored is { Status: not IngestionDocumentStatus.InProgress }
                && stored.ContentHash == hash;
            var orphaned = bytesUnchanged
                ? 0
                : await RemoveIndexedChunksAsync(source.Id, item.DocumentId, counters, cancellationToken)
                    .ConfigureAwait(false);

            await WriteStateAsync(
                source.Id, item, runId, hash, documentRecipe, extractorId: null,
                chunkCount: bytesUnchanged ? stored!.ChunkCount : 0,
                IngestionDocumentStatus.Unsupported, failure.Message, metadataHash, cancellationToken).ConfigureAwait(false);

            return new DocumentRun(
                new IngestionDocumentResult(
                    item.DocumentId, IngestionDocumentOutcome.Unsupported, null, 0, orphaned, 0, 0, 0,
                    _time.GetElapsedTime(started), failure),
                Abandoned: false,
                SuspendReason: null,
                Thrown: null);
        }

        IngestionLog.ExtractorSelected(_logger, item.DocumentId, extractor.Id, extractor.Version);

        // ---- Extraction: OpenAsync call TWO of two.
        ExtractedDocument document;
        var context = new ExtractionContext(
            source.Id, collection, opts.MaxDocumentBytes, opts.Extraction, _logger);
        try
        {
            Report(IngestionStage.Extracting);
            document = await extractor.ExtractAsync(item, context, cancellationToken).ConfigureAwait(false);
        }
        catch (EdgeExtractionException ex) when (ex.Code is EdgeErrorCode.DocumentEncrypted
            or EdgeErrorCode.DocumentMalformed
            or EdgeErrorCode.DocumentEncodingUndecodable
            or EdgeErrorCode.IngestionDocumentTooLarge
            or EdgeErrorCode.DocumentPageBudgetExceeded)
        {
            // The TYPED extraction faults pass through unchanged: an extractor that knows what
            // went wrong says so.
            return await RecordFailureAsync(
                item, source.Id, runId, stored, Failure(ex), started, cancellationToken, ex, hash, documentRecipe, metadataHash)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // 6102 - the catch-all that stops a NullReferenceException in a third-party parser from
            // becoming an unhandled run fault. An extractor that does not know gets one honest code
            // rather than a leaked exception type.
            var wrapped = new EdgeExtractionException(
                EdgeErrorCode.ExtractionFailed,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Extractor '{0}' failed on document '{1}'.",
                    extractor.Id,
                    item.DocumentId),
                ex)
            {
                ExtractorName = extractor.Id,
                SourceId = source.Id,
                DocumentId = item.DocumentId,
                RunId = runId,
                Remediation =
                    "The extractor threw an exception it does not diagnose. The original fault is the " +
                    "InnerException.",
            };

            return await RecordFailureAsync(
                item, source.Id, runId, stored, Failure(wrapped), started, cancellationToken, wrapped, hash, documentRecipe, metadataHash)
                .ConfigureAwait(false);
        }

        if (!document.HasTextLayer || document.Text.Length == 0)
        {
            IngestionLog.DocumentNoTextLayer(_logger, item.DocumentId, extractor.Id);
            var failure = new IngestionFailure(
                EdgeErrorCode.DocumentHasNoTextLayer,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Document '{0}' carries no extractable text layer.",
                    item.DocumentId),
                extractor.Id,
                "Run OCR over the document first, or exclude it from the source's search pattern.");

            // A document that had text and no longer does - emptied, or replaced by a scan - still
            // has its old chunks in the index. The row written below says it has none and the hash
            // gate then skips it on every later run, so this is the only place they can go.
            var orphaned = await RemoveIndexedChunksAsync(source.Id, item.DocumentId, counters, cancellationToken)
                .ConfigureAwait(false);

            await WriteStateAsync(
                source.Id, item, runId, hash, documentRecipe, extractor.Id, chunkCount: 0,
                IngestionDocumentStatus.NoTextLayer, failure.Message, metadataHash, cancellationToken).ConfigureAwait(false);

            return new DocumentRun(
                new IngestionDocumentResult(
                    item.DocumentId, IngestionDocumentOutcome.NoTextLayer, extractor.Id, 0, orphaned, 0, 0, 0,
                    _time.GetElapsedTime(started), failure),
                Abandoned: false,
                SuspendReason: null,
                Thrown: null);
        }

        // ---- Chunk, hash the chunks, assign duplicate ordinals and keys.
        var chunkOptions = _registration.Chunking!;
        Report(IngestionStage.Chunking);
        var chunker = selected!;
        var tokenizer = _registration.Tokenizer!;
        var custom = _registration.Chunkers.IsCustom(chunker);
        var drafts = new List<ChunkDraft>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var draft in chunker.Chunk(document, chunkOptions, tokenizer))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (custom)
                {
                    ChunkAssembly.Validate(chunker.Id, draft, drafts.Count, document.Text, chunkOptions, tokenizer);
                }

                drafts.Add(draft);
            }
        }
        catch (EdgeChunkingException ex)
        {
            var failure = Failure(ex) with { ExtractorId = extractor.Id };
            return await RecordFailureAsync(
                item, source.Id, runId, stored, failure, started, cancellationToken, ex, hash, documentRecipe, metadataHash)
                .ConfigureAwait(false);
        }

        var identified = ChunkDiff.Identify(source.Id, item.DocumentId, drafts);

        // ---- Diff (spec 9.4 steps 4 and 5).
        var storedRows = await ChunkDiff.ReadStoredAsync(
            _database, _dataTable, source.Id, item.DocumentId, compareDisplay: custom, cancellationToken).ConfigureAwait(false);
        var diff = ChunkDiff.Compare(identified, storedRows, opts.RepairOrdinals);

        // Spec 9.2: a document whose recipe changed is dirty regardless of its content hash, because
        // a chunk's vector is a function of the recipe as well as of its text. The diff keys on the
        // text alone, so an extractor upgrade can leave all keys unchanged. On drift every fresh
        // chunk is re-embedded over its own key - the upsert replaces the row and its vec0 vector -
        // and only the rows with no fresh counterpart are deleted.
        if (recipeDrifted)
        {
            diff = diff with { Added = identified, Unchanged = [], Repaired = [] };
        }

        // Every declared field, now that the extractor's values exist. Unchanged and repaired chunks
        // keep their vectors and take the values here, before any embed, so a failure below cannot
        // leave them under the old ones.
        Dictionary<string, object?>? metadata = null;
        if (_metadataFields.Length != 0)
        {
            metadata = SelectedMetadata.Select(
                _metadataFields, Lookup(host), Lookup(document.Metadata), source.Id, item.DocumentId);

            // This is also where the pass starts changing the document, so its row is marked here
            // even when there is no stored chunk to rewrite.
            if (storedRows.Count != 0 || stored is not null)
            {
                await ApplyMetadataAsync(source.Id, item.DocumentId, metadata, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (stored is not null && diff.Added.Count + diff.Removed.Count + diff.Repaired.Count != 0)
        {
            await ChangeChunksAsync(
                source.Id, item.DocumentId, static (_, _, _) => Task.FromResult(true), cancellationToken).ConfigureAwait(false);
        }

        var facts = new DocumentFacts(
            source.Id, item.DocumentId, extractor.Id, document.MediaType, _time.GetUtcNow(), metadata);

        var added = 0;
        var reused = 0;
        long tokens = 0;

        // ---- Reuse. Read BEFORE this document writes anything, and long before the end-of-run
        // prune, so a rename's old id - still in the state table and the data table until that
        // prune - is a donor for its new one within the same run.
        var donor = diff.Added.Count == 0
            ? null
            : await FindReuseDonorAsync(scope, collection, source.Id, item.DocumentId, hash, documentRecipe, identified, cancellationToken)
                .ConfigureAwait(false);

        // ---- a. windowed embed + upsert, with the three evaluations before EACH window.
        for (var offset = 0; offset < diff.Added.Count;)
        {
            var gate = await AwaitGateAsync(scope, documentBoundary: false, cancellationToken)
                .ConfigureAwait(false);
            if (gate.Stop)
            {
                // Suspending here abandons the document WITHOUT its state row, so it stays dirty
                // and the next run re-enters at spec 9.4 step 4 and adds only the remainder.
                return DocumentRun.Abandon(item.DocumentId, gate.Reason);
            }

            _registration.CheckSpace?.Invoke();
            var take = Math.Min(gate.BatchSize, diff.Added.Count - offset);
            var window = diff.Added.Skip(offset).Take(take).ToList();

            // The donor's vectors, when it has a readable one for every chunk of this window: the
            // same rows, the same single upsert, no generator call. Anything less and the window
            // is embedded exactly as it would have been without a donor.
            var copied = false;
            if (donor is not null)
            {
                Report(IngestionStage.Writing);
                copied = await _writer.TryWriteReusedWindowAsync(
                    window, [.. window.Select(c => donor.KeyByChunk[c.Key])], facts, _dimensions, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (copied)
            {
                reused += window.Count;
            }
            else
            {
                Report(IngestionStage.Embedding);
                var result = await _writer.WriteWindowAsync(window, facts, cancellationToken).ConfigureAwait(false);

                counters.EmbedCalls += result.EmbedCalls;
                counters.TokensEmbedded += result.TokensEmbedded;
                counters.TokensFromGenerator = result.UsageFromGenerator;

                // Spec 9.5 / spec 12's tokensEmbeddedSource. The fact is established here, per
                // window, and the diagnostics contributor is synchronous, so it has to be carried
                // on the registration rather than recomputed.
                _registration.TokensEmbeddedSource = result.UsageFromGenerator ? "usage" : "counted";
                tokens += result.TokensEmbedded;
            }

            added += window.Count;
            counters.ChunksAdded += window.Count;
            offset += take;
        }

        // ---- b. delete, AFTER every addition landed.
        if (diff.Removed.Count != 0)
        {
            Report(IngestionStage.Writing);
            await _writer.DeleteAsync(
                [.. diff.Removed.Select(r => r.Key)], opts.DeleteBatchSize, facts, cancellationToken)
                .ConfigureAwait(false);
            counters.ChunksRemoved += diff.Removed.Count;
        }

        // ---- c. repair.
        var repaired = 0;
        if (diff.Repaired.Count != 0)
        {
            Report(IngestionStage.Repairing);
            await _writer.RepairAsync(diff.Repaired, facts, cancellationToken).ConfigureAwait(false);
            repaired = diff.Repaired.Count;
            counters.ChunksRepaired += repaired;
        }

        counters.ChunksUnchanged += diff.Unchanged.Count;

        // ---- d. the state row, LAST.
        await WriteStateAsync(
            source.Id, item, runId, hash, documentRecipe, extractor.Id, identified.Count,
            IngestionDocumentStatus.Indexed, error: null, metadataHash, cancellationToken).ConfigureAwait(false);

        // This document is now a donor too: a duplicate later in the same run reuses it.
        scope.IndexedHashes?.Add(hash);

        if (reused != 0)
        {
            IngestionLog.VectorsReused(_logger, item.DocumentId, reused, donor!.DocumentId, donor.SourceId);
        }

        IngestionLog.DocumentIndexed(_logger, item.DocumentId, added, diff.Removed.Count, repaired);

        return new DocumentRun(
            new IngestionDocumentResult(
                item.DocumentId,
                IngestionDocumentOutcome.Indexed,
                extractor.Id,
                added,
                diff.Removed.Count,
                diff.Unchanged.Count,
                repaired,
                tokens,
                _time.GetElapsedTime(started),
                Failure: null),
            Abandoned: false,
            SuspendReason: null,
            Thrown: null);

        void Report(IngestionStage stage) => Current = Current is { } current
            ? current with { Stage = stage, CurrentDocumentId = item.DocumentId }
            : null;
    }

    /// <summary>
    /// Deletes whatever earlier runs indexed for a document this run has nothing to index for.
    /// Read first, and by what is actually in the table rather than by the state row's count: a run
    /// suspended mid-document leaves chunks and no row by design, and a document that never had any
    /// should cost a read here, not a write transaction. The row is marked in the same transaction,
    /// so a stop before the next checkpoint cannot leave it vouching for chunks that are gone.
    /// </summary>
    private async Task<int> RemoveIndexedChunksAsync(
        string sourceId, string documentId, RunCounters counters, CancellationToken cancellationToken)
    {
        if (await StoredChunkCountAsync(sourceId, documentId, cancellationToken).ConfigureAwait(false) == 0)
        {
            return 0;
        }

        var removed = await ChangeChunksAsync(
            sourceId,
            documentId,
            async (connection, transaction, ct) =>
            {
                var deleted = await _writer.DeleteDocumentChunksAsync(connection, transaction, sourceId, documentId, ct)
                    .ConfigureAwait(false);
                await _writer.ThrowIfChunksRemainAsync(connection, transaction, sourceId, documentId, [], ct)
                    .ConfigureAwait(false);
                return deleted;
            },
            cancellationToken).ConfigureAwait(false);
        counters.ChunksRemoved += removed;
        return removed;
    }

    /// <summary>
    /// Marks a document's state row and changes its stored chunks, in one transaction. The mark is a
    /// checkpoint write, so when it does not land the run fails as it does for the final one: the
    /// fault is the state table's, not the document's. A fault in <paramref name="change"/> itself
    /// passes through unchanged. Either way the transaction rolls back and the row still describes
    /// the chunks that are there.
    /// </summary>
    private async Task<T> ChangeChunksAsync<T>(
        string sourceId,
        string documentId,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> change,
        CancellationToken cancellationToken)
    {
        var changing = false;
        try
        {
            return await _database.ExecuteInTransactionAsync(
                async (connection, transaction, ct) =>
                {
                    await _state.MarkInProgressAsync(
                        connection, transaction, _registration.CollectionName, sourceId, documentId, ct).ConfigureAwait(false);
                    changing = true;
                    var result = await change(connection, transaction, ct).ConfigureAwait(false);
                    changing = false;
                    return result;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!changing && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            throw CheckpointFailed(
                "The ingestion state row for document '{0}' could not be marked before its chunks changed.",
                sourceId, documentId, runId: null, ex);
        }
    }

    /// <summary>
    /// Another document of this collection whose stored chunks are exactly the ones this document
    /// is about to write - a rename, a move, a copy - so their vectors can be copied rather than
    /// embedded. Three conditions, every one of them required:
    /// <list type="number">
    /// <item>its state row is <c>Indexed</c>, under the recipe this document composes NOW, over the
    /// bytes this document hashed to - so every input of spec 9.2's "a chunk's vector is a pure
    /// function of a tuple" is the same;</item>
    /// <item>that row counts exactly as many chunks as this document's chunking produced;</item>
    /// <item>the donor's stored rows ARE those chunks, position for position: the same embed-text
    /// hash, ordinal and offsets. A donor torn by a suspended re-index of its own, or touched by
    /// anything outside SP3, fails here.</item>
    /// </list>
    /// The vectors themselves are checked again, row by row, when each window is written. Anything
    /// unreadable is "no donor": this never fails the document, it only declines to save the embed.
    /// </summary>
    private async Task<ReuseDonor?> FindReuseDonorAsync(
        RunScope scope,
        string collection,
        string sourceId,
        string documentId,
        ContentHash hash,
        IngestionRecipe recipe,
        IReadOnlyList<IdentifiedChunk> identified,
        CancellationToken cancellationToken)
    {
        try
        {
            var indexed = scope.IndexedHashes ??= await _state.ListIndexedContentHashesAsync(collection, cancellationToken)
                .ConfigureAwait(false);
            if (!indexed.Contains(hash))
            {
                return null;
            }

            var candidates = await _state.FindReuseDonorsAsync(
                collection, hash, recipe.HashValue, sourceId, documentId, MaxReuseCandidates, cancellationToken)
                .ConfigureAwait(false);

            foreach (var candidate in candidates)
            {
                // The query filtered on all of this; it is restated because it is the condition
                // reuse is safe under, and a filter in a WHERE clause is easy to edit away.
                if (candidate.Status != IngestionDocumentStatus.Indexed
                    || candidate.RecipeHash != recipe.HashValue
                    || candidate.ContentHash != hash
                    || candidate.ChunkCount != identified.Count
                    || (string.Equals(candidate.SourceId, sourceId, StringComparison.Ordinal)
                        && string.Equals(candidate.DocumentId, documentId, StringComparison.Ordinal)))
                {
                    continue;
                }

                var rows = await ChunkDiff.ReadStoredAsync(
                    _database, _dataTable, candidate.SourceId, candidate.DocumentId, compareDisplay: false, cancellationToken)
                    .ConfigureAwait(false);
                if (!SameChunks(rows, identified))
                {
                    continue;
                }

                var keyByChunk = new Dictionary<string, string>(identified.Count, StringComparer.Ordinal);
                for (var i = 0; i < identified.Count; i++)
                {
                    keyByChunk[identified[i].Key] = rows[i].Key;
                }

                return new ReuseDonor(candidate.SourceId, candidate.DocumentId, keyByChunk);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The stored rows (in ordinal order) are the fresh chunks, one for one.</summary>
    private static bool SameChunks(IReadOnlyList<StoredChunkRow> rows, IReadOnlyList<IdentifiedChunk> identified)
    {
        if (rows.Count != identified.Count)
        {
            return false;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var chunk = identified[i];
            if (row.ContentHash != chunk.ContentHash
                || row.Ordinal != chunk.Draft.Ordinal
                || row.CharStart != chunk.Draft.CharStart
                || row.CharEnd != chunk.Draft.CharEnd)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 6052, recorded. The row is the memory: it stores the size and time the source declared and a
    /// message that names the ceiling, which is what lets the next run recognise the same verdict
    /// without opening the file (see <see cref="Remembers"/>).
    /// </summary>
    private async Task<DocumentRun> RecordTooLargeAsync(
        DocumentSourceItem item,
        string sourceId,
        string runId,
        IngestionDocumentState? stored,
        IngestionFailure failure,
        long started,
        ContentHash metadataHash,
        CancellationToken cancellationToken)
    {
        var recorded = await RecordFailureAsync(
            item, sourceId, runId, stored, failure, started, cancellationToken, metadataHash: metadataHash)
            .ConfigureAwait(false);
        return recorded with { CountsTowardAbort = false };
    }

    /// <summary>True when the stored row is a failure that already says exactly <paramref name="failure"/>.</summary>
    private static bool Remembers(IngestionDocumentState? stored, IngestionFailure failure) =>
        stored is { Status: IngestionDocumentStatus.Failed, ChunkCount: 0 }
        && string.Equals(stored.Error, failure.Message, StringComparison.Ordinal);

    /// <summary>
    /// The skip for a verdict an earlier run recorded and nothing has overturned. Stamped like any
    /// other skip, so the row still reads as seen by this run; the row itself, and so its status in
    /// <c>GetStatusAsync</c>, is left as it was.
    /// </summary>
    private async Task<DocumentRun> SkipRememberedAsync(
        string collection,
        string sourceId,
        DocumentSourceItem item,
        string runId,
        IngestionDocumentState stored,
        string gate,
        long started,
        CancellationToken cancellationToken)
    {
        StampLater(collection, sourceId, item.DocumentId, runId);
        IngestionLog.DocumentSkipped(_logger, item.DocumentId, gate);
        return DocumentRun.Skipped(item.DocumentId, stored.ExtractorId, _time.GetElapsedTime(started));
    }

    private async Task<DocumentRun> RecordFailureAsync(
        DocumentSourceItem item,
        string sourceId,
        string runId,
        IngestionDocumentState? stored,
        IngestionFailure failure,
        long started,
        CancellationToken cancellationToken,
        Exception? thrown = null,
        ContentHash? contentHash = null,
        IngestionRecipe? recipe = null,
        ContentHash metadataHash = default,
        int removed = 0)
    {
        IngestionLog.DocumentFailed(_logger, item.DocumentId, failure.Code, failure.Message, thrown);

        // A window can commit before the first checkpoint. Only cache a terminal failure
        // when there are no vectors left to repair.
        // A row a pass stopped under says neither how many chunks are stored nor which bytes they
        // came from.
        var stopped = stored?.Status == IngestionDocumentStatus.InProgress;
        var retained = stopped ? 0 : stored?.ChunkCount ?? 0;
        if (retained == 0)
        {
            retained = await StoredChunkCountAsync(sourceId, item.DocumentId, cancellationToken).ConfigureAwait(false);
        }

        var storedHash = stopped ? null : stored?.ContentHash;

        var row = new IngestionDocumentState(
            sourceId,
            item.DocumentId,
            (retained > 0 ? storedHash : contentHash ?? storedHash) ?? ContentHash.Zero,
            (retained > 0 ? stored?.RecipeHash : recipe?.HashValue ?? stored?.RecipeHash) ?? ContentHash.Zero,
            retained > 0 ? stored?.SizeBytes : item.SizeBytes,
            retained > 0 ? stored?.ModifiedUtc : item.LastModifiedUtc,
            stored?.ExtractorId ?? failure.ExtractorId,
            retained,
            IngestionDocumentStatus.Failed,
            failure.Message,
            runId,
            _time.GetUtcNow(),
            metadataHash);

        await CheckpointAsync(row, cancellationToken).ConfigureAwait(false);

        return new DocumentRun(
            new IngestionDocumentResult(
                item.DocumentId, IngestionDocumentOutcome.Failed, failure.ExtractorId, 0, removed, 0, 0, 0,
                _time.GetElapsedTime(started), failure),
            Abandoned: false,
            SuspendReason: null,
            thrown);
    }

    private Task WriteStateAsync(
        string sourceId,
        DocumentSourceItem item,
        string runId,
        ContentHash contentHash,
        IngestionRecipe recipe,
        string? extractorId,
        int chunkCount,
        string status,
        string? error,
        ContentHash metadataHash,
        CancellationToken cancellationToken) =>
        CheckpointAsync(
            new IngestionDocumentState(
                sourceId,
                item.DocumentId,
                contentHash,
                recipe.HashValue,
                item.SizeBytes,
                item.LastModifiedUtc,
                extractorId,
                chunkCount,
                status,
                error,
                runId,
                _time.GetUtcNow(),
                metadataHash),
            cancellationToken);

    /// <summary>
    /// The item the rest of the run sees. Without a declared field nothing that is stored comes from
    /// the metadata, and the host's own dictionary passes through.
    /// </summary>
    private DocumentSourceItem Freeze(DocumentSourceItem arrived) => _metadataFields.Length == 0
        ? arrived
        : ItemsIngestionSource.Detach(arrived, _metadataFields.Select(f => f.Name));

    /// <summary>
    /// The host's values for the declared fields, out of the frozen item. Why they could not be read
    /// is returned, because only an access field makes that more than the document's own failure.
    /// </summary>
    private HostMetadata ReadHostMetadata(DocumentSourceItem item)
    {
        if (_metadataFields.Length == 0 || item.Metadata is not { } values)
        {
            return default;
        }

        var host = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var field in _metadataFields)
            {
                if (values.TryGetValue(field.Name, out var value) && value is not null)
                {
                    host[field.Name] = value;
                }
            }
        }
        catch (Exception ex)
        {
            return new HostMetadata(null, ExceptionDispatchInfo.Capture(ex));
        }

        return new HostMetadata(host, null);
    }

    /// <summary>The fingerprint a document's state row is written under. Zero when no field is declared.</summary>
    private ContentHash MetadataHash(Dictionary<string, string>? host) => _metadataFields.Length == 0
        ? ContentHash.Zero
        : IngestionMetadataField.Fingerprint(_metadataFields, _registration.Options.MetadataPolicyVersion, host);

    /// <summary>
    /// Brings a document's stored chunks under the host's values before anything else looks at it.
    /// Without a valid access value nothing of the document stays searchable. What is stored is read
    /// from the table, not from the row: a run that stopped inside a new document left chunks and
    /// no row, and they take the host's values too.
    /// </summary>
    /// <returns>
    /// Whether the row was already written under these values, why they are unusable, or null, and
    /// how many chunks that removed.
    /// </returns>
    private async Task<(bool Current, EdgeIngestionException? Invalid, int Removed)> ApplyHostMetadataAsync(
        string sourceId,
        string documentId,
        IngestionDocumentState? stored,
        HostMetadata read,
        ContentHash metadataHash,
        RunCounters counters,
        CancellationToken cancellationToken)
    {
        if (_metadataFields.Length == 0)
        {
            return (true, null, 0);
        }

        Dictionary<string, object?> supplied;
        try
        {
            if (read.Fault is { } fault)
            {
                throw new EdgeIngestionException(
                    EdgeErrorCode.IngestionMetadataInvalid,
                    string.Format(
                        CultureInfo.InvariantCulture, "The metadata of document '{0}' could not be read.", documentId),
                    fault.SourceException)
                {
                    SourceId = sourceId,
                    DocumentId = documentId,
                    Remediation =
                        "What DocumentSourceItem.Metadata threw is the inner exception of the logged exception, or of " +
                        "the one FailFast throws; for items passed as an IEnumerable it can be one level further in. " +
                        "The document stays out of the index until a run can read it.",
                };
            }

            supplied = SelectedMetadata.Select(
                _metadataFields, Lookup(read.Values), extracted: null, sourceId, documentId);
        }
        catch (EdgeIngestionException ex) when (ex.Code is EdgeErrorCode.IngestionMetadataInvalid)
        {
            var removed = await RemoveIndexedChunksAsync(sourceId, documentId, counters, cancellationToken)
                .ConfigureAwait(false);
            return (false, ex, removed);
        }

        if (stored is { Status: not IngestionDocumentStatus.InProgress } && stored.MetadataHash == metadataHash)
        {
            return (true, null, 0);
        }

        if (await StoredChunkCountAsync(sourceId, documentId, cancellationToken).ConfigureAwait(false) != 0)
        {
            await ApplyMetadataAsync(sourceId, documentId, supplied, cancellationToken, enforce: _access).ConfigureAwait(false);
        }

        return (false, null, 0);
    }

    /// <summary>
    /// Writes the values onto the document's stored chunks and marks its state row, in one
    /// transaction. Until a pass finishes, both gates decline the document, so values a pass wrote
    /// and then did not finish under are never vouched for by the row an earlier pass left,
    /// whatever the host supplies next. With <paramref name="enforce"/> the access values are read
    /// back before it commits.
    /// </summary>
    private Task<bool> ApplyMetadataAsync(
        string sourceId,
        string documentId,
        Dictionary<string, object?> values,
        CancellationToken cancellationToken,
        bool enforce = false) =>
        ChangeChunksAsync(
            sourceId,
            documentId,
            async (connection, transaction, ct) =>
            {
                await _writer.SetMetadataAsync(connection, transaction, sourceId, documentId, values, ct)
                    .ConfigureAwait(false);
                if (enforce)
                {
                    KeyValuePair<string, object?>[] access = [.. _metadataFields
                        .Where(f => f.Kind == IngestionMetadataKind.Access)
                        .Select(f => KeyValuePair.Create(f.Name, values[f.Name]))];
                    await _writer.ThrowIfChunksRemainAsync(connection, transaction, sourceId, documentId, access, ct)
                        .ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken);

    /// <summary>What is in the table for a document, which a state row's count can understate.</summary>
    private async Task<int> StoredChunkCountAsync(string sourceId, string documentId, CancellationToken cancellationToken)
    {
        var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return checked((int)await connection.ScalarAsync<long>(
                $"""
                 SELECT COUNT(*) FROM "{_dataTable}"
                 WHERE "{IngestionColumns.SourceId}"=$s AND "{IngestionColumns.DocumentId}"=$d
                 """,
                [new("$s", sourceId), new("$d", documentId)], cancellationToken).ConfigureAwait(false));
        }
    }

    private static Func<string, string?> Lookup(IReadOnlyDictionary<string, string>? values) =>
        key => values is not null && values.TryGetValue(key, out var value) ? value : null;

    private async Task CheckpointAsync(IngestionDocumentState row, CancellationToken cancellationToken)
    {
        try
        {
            await _state.UpsertDocumentAsync(
                _registration.CollectionName, row, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw CheckpointFailed(
                "The ingestion state row for document '{0}' could not be written.",
                row.SourceId, row.DocumentId, row.LastRunId, ex);
        }

        IngestionLog.StateCommitted(_logger, row.DocumentId, row.Status);
        _control.SignalCheckpoint();
    }

    /// <summary>6205, which ends the run.</summary>
    private static EdgeIngestionException CheckpointFailed(
        string message, string sourceId, string documentId, string? runId, Exception inner) =>
        new(
            EdgeErrorCode.IngestionCheckpointWriteFailed,
            string.Format(CultureInfo.InvariantCulture, message, documentId),
            inner)
        {
            SourceId = sourceId,
            DocumentId = documentId,
            RunId = runId,
            Remediation =
                "An unwritten checkpoint means the next run would redo work it believes is done, so the run " +
                "aborts. The transaction rolled back, so the document stays at its previous state.",
        };

    /// <summary>
    /// <see cref="Evaluate"/> plus the waiting spec 10.2 attaches to it, which is the ONLY form the
    /// runner uses at a boundary.
    /// <para>
    /// A <see cref="ThrottlePauseBehavior.Wait"/> pause "delays and re-evaluates": the delay is
    /// followed by a fresh evaluation and the loop does not release until an evaluation stops
    /// pausing — or until the stop, cancellation or budget checks at the top of
    /// <see cref="Evaluate"/> end the run, which is what keeps a permanently-pausing throttle from
    /// wedging a run that carries a budget or a token. Delaying once and then proceeding would
    /// process the very document the throttle is still refusing, which is the whole of what
    /// <see cref="ThrottlePauseBehavior.Suspend"/> and <see cref="ThrottlePauseBehavior.Wait"/>
    /// disagree about.
    /// </para>
    /// <para>
    /// A plain (non-pause) delay is different and is honoured exactly once: the throttle asked the
    /// run to slow down, not to hold.
    /// </para>
    /// </summary>
    private async ValueTask<GateDecision> AwaitGateAsync(
        RunScope scope,
        bool documentBoundary,
        CancellationToken cancellationToken)
    {
        var gate = Evaluate(scope, documentBoundary, cancellationToken);

        while (!gate.Stop && gate.Paused)
        {
            await Task.Delay(gate.Delay, _time, cancellationToken).ConfigureAwait(false);
            gate = Evaluate(scope, documentBoundary, cancellationToken);
        }

        if (!gate.Stop && gate.Delay > TimeSpan.Zero)
        {
            await Task.Delay(gate.Delay, _time, cancellationToken).ConfigureAwait(false);
        }

        return gate;
    }

    /// <summary>
    /// Spec 10.2's three evaluations, in order: stop or cancel, then budget, then throttle.
    /// Cancellation is checked HERE, before any transaction is opened, and never inside one.
    /// </summary>
    private GateDecision Evaluate(
        RunScope scope,
        bool documentBoundary,
        CancellationToken cancellationToken)
    {
        var budget = scope.Budget;
        var configuredBatch = scope.ConfiguredBatch;
        var counters = scope.Counters;

        if (_control.Stop is { Reason: { } stopReason } stop)
        {
            // Spec 10.2 step 1: a stop that came FROM LIFECYCLE is Suspended; Cancelled is the
            // caller-cancelled case. The distinction is carried by a flag rather than a
            // "lifecycle:" prefix, because the observer's memory:critical stop wears spec 10.2's
            // own reason string and has no prefix to match on.
            return new GateDecision(
                true,
                stop.FromLifecycle ? IngestionRunOutcome.Suspended : IngestionRunOutcome.Cancelled,
                stopReason,
                configuredBatch,
                TimeSpan.Zero);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new GateDecision(
                true, IngestionRunOutcome.Cancelled, SuspendCallerStop, configuredBatch, TimeSpan.Zero);
        }

        var elapsed = _time.GetElapsedTime(scope.StartTimestamp);
        if (budget.MaxDuration is { } maxDuration && elapsed >= maxDuration)
        {
            return Suspend("budget:duration");
        }

        // MaxDocuments is a DOCUMENT-boundary ceiling only. Re-applying it before each write
        // window would abandon the very document that just made the count reach the ceiling,
        // leaving it half-written and un-checkpointed for no reason.
        if (documentBoundary && budget.MaxDocuments is { } maxDocuments && counters.DocumentsSeen >= maxDocuments)
        {
            return Suspend("budget:documents");
        }

        if (budget.MaxChunks is { } maxChunks && counters.ChunksAdded >= maxChunks)
        {
            return Suspend("budget:chunks");
        }

        if (budget.MaxTokens is { } maxTokens && counters.TokensEmbedded >= maxTokens)
        {
            return Suspend("budget:tokens");
        }

        var current = _control.ApplyShrink(configuredBatch);
        var decision = _throttle.Evaluate(new IngestionThrottleContext(
            configuredBatch, current, counters.DocumentsSeen, counters.ChunksAdded, elapsed));

        if (decision.Reason is { } signalled)
        {
            _registration.LastThrottleReason = signalled;
        }

        if (decision.Pause)
        {
            var reason = decision.Reason ?? "throttle:pause";
            _registration.LastThrottleReason = reason;
            IngestionLog.ThrottlePaused(_logger, reason);
            if (_registration.Options.PauseBehavior is ThrottlePauseBehavior.Suspend)
            {
                return Suspend(reason);
            }

            return new GateDecision(
                false,
                IngestionRunOutcome.Completed,
                reason,
                Math.Max(1, Math.Min(decision.BatchSize, current)),
                decision.Delay > TimeSpan.Zero ? decision.Delay : TimeSpan.FromMilliseconds(250),
                Paused: true);
        }

        var batch = Math.Max(1, Math.Min(decision.BatchSize <= 0 ? current : decision.BatchSize, current));
        if (batch != configuredBatch && decision.Reason is { } adjusted)
        {
            IngestionLog.ThrottleAdjusted(_logger, configuredBatch, batch, adjusted);
        }

        return new GateDecision(false, IngestionRunOutcome.Completed, decision.Reason, batch, decision.Delay);

        GateDecision Suspend(string reason) =>
            new(true, IngestionRunOutcome.Suspended, reason, configuredBatch, TimeSpan.Zero);
    }

    /// <summary>Queues one skipped document's stamp; see <see cref="_pendingStamps"/>.</summary>
    private void StampLater(string collection, string sourceId, string documentId, string runId)
    {
        _stampTarget ??= (collection, sourceId, runId);
        _pendingStamps.Add(documentId);
    }

    private async Task FlushStampsAsync(CancellationToken cancellationToken)
    {
        if (_pendingStamps.Count == 0 || _stampTarget is not { } target)
        {
            return;
        }

        await _state.StampManyAsync(
            target.Collection, target.SourceId, _pendingStamps, target.RunId, cancellationToken)
            .ConfigureAwait(false);
        _pendingStamps.Clear();
        _stampTarget = null;
    }

    private async Task FinishAsync(
        string runId,
        IngestionRunOutcome outcome,
        string? suspendReason,
        RunCounters counters,
        long startTimestamp,
        string? error,
        CancellationToken cancellationToken)
    {
        // Every way a run ends comes through here, so this is where the last batch of stamps is
        // written - before the run row says the run is over, and whatever the run's own token.
        await FlushStampsAsync(CancellationToken.None).ConfigureAwait(false);

        var finishedUtc = _time.GetUtcNow();

        // Spec 12's lastRun* keys. Recorded BEFORE the write, so a run row that fails to finish
        // still leaves diagnostics able to say what the run did - the alternative reports nothing
        // about precisely the run someone is trying to diagnose.
        _registration.LastRun = new IngestionLastRun(
            runId,
            outcome,
            suspendReason,
            finishedUtc,
            _time.GetElapsedTime(startTimestamp),
            counters.DocumentsIndexed,
            counters.DocumentsSkipped,
            counters.DocumentsFailed,
            counters.ChunksAdded,
            counters.ChunksRemoved,
            counters.EmbedCalls,
            counters.TokensEmbedded);

        await _state.FinishRunAsync(
            _registration.CollectionName,
            runId,
            outcome,
            suspendReason,
            counters.DocumentsIndexed,
            counters.ChunksAdded,
            counters.ChunksRemoved,
            error,
            finishedUtc,
            _registration.Options.RunHistoryLimit,
            _registration.Profile is not null,
            cancellationToken).ConfigureAwait(false);
    }

    private static IngestionFailure TooLarge(DocumentSourceItem item, long? declared, long ceiling) =>
        new(
            EdgeErrorCode.IngestionDocumentTooLarge,
            string.Format(
                CultureInfo.InvariantCulture,
                declared is null
                    ? "Document '{0}' exceeds IngestionOptions.MaxDocumentBytes ({2} bytes); the counted read stopped there."
                    : "Document '{0}' declares {1} bytes, over IngestionOptions.MaxDocumentBytes ({2} bytes).",
                item.DocumentId,
                declared ?? 0,
                ceiling),
            ExtractorId: null,
            "Raise IngestionOptions.MaxDocumentBytes, or exclude the file. On iOS a 200 MB PDF is a jetsam, and a " +
            "jetsam loses the run as well as the document.");

    private static IngestionFailure Failure(Exception exception) => exception switch
    {
        EdgeExtractionException extraction => new IngestionFailure(
            extraction.Code, extraction.Message, extraction.ExtractorName, extraction.Remediation),
        EdgeIngestionException ingestion => new IngestionFailure(
            ingestion.Code, ingestion.Message, ExtractorId: null, ingestion.Remediation),
        EdgeException edge => new IngestionFailure(edge.Code, edge.Message),
        _ => new IngestionFailure(EdgeErrorCode.ExtractionFailed, exception.Message),
    };

    /// <param name="Stop">The run ends here, with <paramref name="Outcome"/>.</param>
    /// <param name="Outcome">The outcome a stop carries.</param>
    /// <param name="Reason">The suspend or throttle reason string.</param>
    /// <param name="BatchSize">The batch the next write window may use.</param>
    /// <param name="Delay">How long to wait before doing anything.</param>
    /// <param name="Paused">
    /// The throttle PAUSED and <see cref="ThrottlePauseBehavior.Wait"/> is in force. It is a
    /// distinct state from a plain <paramref name="Delay"/>: a delay is honoured once and the work
    /// proceeds, a pause is re-evaluated after the delay and the work does not proceed until an
    /// evaluation stops pausing (spec 10.2).
    /// </param>
    private readonly record struct GateDecision(
        bool Stop, IngestionRunOutcome Outcome, string? Reason, int BatchSize, TimeSpan Delay, bool Paused = false);

    /// <param name="Values">The declared fields the host supplied, or null when it supplied no metadata.</param>
    /// <param name="Fault">What reading them threw.</param>
    private readonly record struct HostMetadata(Dictionary<string, string>? Values, ExceptionDispatchInfo? Fault);

    /// <param name="SourceId">The donor's source.</param>
    /// <param name="DocumentId">The donor document.</param>
    /// <param name="KeyByChunk">This document's chunk key to the donor row holding its vector.</param>
    private sealed record ReuseDonor(string SourceId, string DocumentId, IReadOnlyDictionary<string, string> KeyByChunk);

    /// <summary>
    /// What one run carries into every document and every gate. Built once in
    /// <see cref="RunAsync"/> and dropped with it, so nothing in it is reset by hand between runs.
    /// </summary>
    /// <param name="runId">The run's id.</param>
    /// <param name="recipe">The extractor-independent baseline recipe each document composes its own from.</param>
    /// <param name="options">The caller's options for this run.</param>
    /// <param name="configuredBatch">The write batch before any throttle shrink.</param>
    /// <param name="budget">The run's budget.</param>
    /// <param name="counters">The run's counters.</param>
    /// <param name="startTimestamp">When the run started, on the runner's clock.</param>
    private sealed class RunScope(
        string runId,
        IngestionRecipe recipe,
        IngestionRunOptions options,
        int configuredBatch,
        IngestionBudget budget,
        RunCounters counters,
        long startTimestamp)
    {
        public string RunId { get; } = runId;

        public IngestionRecipe Recipe { get; } = recipe;

        public IngestionRunOptions Options { get; } = options;

        public int ConfiguredBatch { get; } = configuredBatch;

        public IngestionBudget Budget { get; } = budget;

        public RunCounters Counters { get; } = counters;

        public long StartTimestamp { get; } = startTimestamp;

        /// <summary>Whether event 915 has been logged: a recipe change is logged once per run, not once per document.</summary>
        public bool RecipeDriftLogged { get; set; }

        /// <summary>
        /// The content hashes the collection holds Indexed, read once per run on the first document
        /// that has anything to embed, and kept current with what this run indexes. A filter, not a
        /// source of truth: a hit is confirmed against the state table before anything is reused, so
        /// a stale entry costs one query. Null until needed - a run over an unchanged corpus never
        /// reaches an embed and never reads it.
        /// </summary>
        public HashSet<ContentHash>? IndexedHashes { get; set; }
    }

    private sealed record DocumentRun(
        IngestionDocumentResult Result, bool Abandoned, string? SuspendReason, Exception? Thrown)
    {
        /// <summary>
        /// False for a failure that says something about the document rather than about the run,
        /// which <c>AbortAfterConsecutiveErrors</c> must not read as a symptom.
        /// </summary>
        public bool CountsTowardAbort { get; init; } = true;

        public static DocumentRun Skipped(string documentId, string? extractorId, TimeSpan duration) =>
            new(
                new IngestionDocumentResult(
                    documentId, IngestionDocumentOutcome.Skipped, extractorId, 0, 0, 0, 0, 0, duration, null),
                Abandoned: false,
                SuspendReason: null,
                Thrown: null);

        public static DocumentRun Failed(string documentId, IngestionFailure failure, TimeSpan duration) =>
            new(
                new IngestionDocumentResult(
                    documentId, IngestionDocumentOutcome.Failed, failure.ExtractorId, 0, 0, 0, 0, 0, duration, failure),
                Abandoned: false,
                SuspendReason: null,
                Thrown: null);

        public static DocumentRun Abandon(string documentId, string? reason) =>
            new(
                new IngestionDocumentResult(
                    documentId, IngestionDocumentOutcome.Skipped, null, 0, 0, 0, 0, 0, TimeSpan.Zero, null),
                Abandoned: true,
                reason,
                Thrown: null);
    }

    private sealed class RunCounters
    {
        public int DocumentsSeen { get; set; }

        public int DocumentsSkipped { get; set; }

        public int DocumentsIndexed { get; set; }

        public int DocumentsRemoved { get; set; }

        public int DocumentsFailed { get; set; }

        public int ChunksAdded { get; set; }

        public int ChunksRemoved { get; set; }

        public int ChunksUnchanged { get; set; }

        public int ChunksRepaired { get; set; }

        public long TokensEmbedded { get; set; }

        public int EmbedCalls { get; set; }

        public bool TokensFromGenerator { get; set; }

        public void Apply(IngestionDocumentResult result)
        {
            switch (result.Outcome)
            {
                case IngestionDocumentOutcome.Indexed:
                    DocumentsIndexed++;
                    break;
                case IngestionDocumentOutcome.Skipped:
                    DocumentsSkipped++;
                    break;
                case IngestionDocumentOutcome.Failed:
                    DocumentsFailed++;
                    break;
                case IngestionDocumentOutcome.Removed:
                    DocumentsRemoved++;
                    break;
                default:
                    break;
            }
        }
    }
}
