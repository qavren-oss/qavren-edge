using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.Ingestion;

public sealed partial class IngestionIndex
{
    private sealed record Inventory(IndexPlan Plan, string Digest,
        Dictionary<(string Source, string Id), (ContentHash Content, ContentHash Recipe)> Documents);

    private IngestionPipeline Pipeline => _services.GetRequiredService<IIngestionPipeline>() as IngestionPipeline
        ?? throw Refuse("Index migration requires the built-in ingestion pipeline.");

    /// <summary>Read the full source inventory and check model and storage readiness without staging.</summary>
    public async Task<IndexPlan> PlanAsync(IndexRebuild request, string? collectionName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = await StartAsync(collectionName, cancellationToken).ConfigureAwait(false);
        using var lease = session.Reader();
        var active = await session.ActiveAsync(cancellationToken).ConfigureAwait(false);
        var target = session.Target(Guid.NewGuid().ToString("N"), request.Profile);
        return (await ScanAsync(session, active, target, request, cancellationToken).ConfigureAwait(false)).Plan;
    }

    private async Task<Inventory> ScanAsync(Session session, Row active, IngestionRegistration target,
        IndexRebuild request, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(request.ReserveBytes);
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var docs = new Dictionary<(string Source, string Id), (ContentHash Content, ContentHash Recipe)>();
        var available = await target.Profile!.IsAvailableAsync(ct).ConfigureAwait(false);
        if (available)
        {
            await IngestionValidateStartupTask.PrepareAsync(target, ct).ConfigureAwait(false);
        }

        var runner = available ? Pipeline.Build(target) : null;
        long bytes = 0;
        long chunks = 0;
        var step = target.Chunking is { } budget ? Math.Max(1, budget.MaxTokens - budget.OverlapTokens)
            : Math.Max(1, target.Options.Model.MaxSequenceLength / 2);
        try
        {
            foreach (var source in request.Sources)
            {
                if (string.IsNullOrWhiteSpace(source.Id) || !DocumentIdEncoding.IsValid(source.Id) || !sources.Add(source.Id))
                {
                    throw Refuse("Each source must have a unique, stable ID.");
                }

                await foreach (var item in source.EnumerateAsync(ct).WithCancellation(ct).ConfigureAwait(false))
                {
                    DocumentIdEncoding.ThrowIfInvalid(item.DocumentId);
                    var stream = await SourceStream.OpenSeekableAsync(item, target.Options.Extraction, source.Id, ct)
                        .ConfigureAwait(false);
                    await using var scope = stream.ConfigureAwait(false);
                    var hash = await ContentHash.OfStreamAsync(stream, target.Options.MaxDocumentBytes, ct: ct)
                        .ConfigureAwait(false) ?? throw Refuse("A document exceeds the configured size limit.");
                    var recipe = runner?.DocumentRecipe(item, target.Recipe!, out _, out _);
                    if (string.IsNullOrWhiteSpace(item.DocumentId)
                        || !docs.TryAdd((source.Id, item.DocumentId), (hash, recipe?.HashValue ?? ContentHash.Zero)))
                    {
                        throw Refuse("Each document needs a unique ID within its source.");
                    }

                    bytes = checked(bytes + stream.Length);
                    chunks = checked(chunks + 1 + stream.Length / step);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refuse("The full source inventory must be readable before rebuilding.");
        }

        using var db = await session.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var known = await db.QueryAsync(
            $"""
            SELECT source_id,document_id FROM "{session.State.DocumentTable}" WHERE collection=$name
            UNION SELECT source_id,document_id FROM "{active.Generation.PhysicalName}"
            """,
            r => (r.GetString(0), r.GetString(1)), [new("$name", active.Generation.PhysicalName)], ct).ConfigureAwait(false);
        if (!known.Where(pair => !docs.ContainsKey(pair)).ToHashSet().SetEquals(request.Removed)
            || (sources.Count == 0 && request.Removed.Count == 0))
        {
            throw Refuse("Supply all source documents or explicitly list the removed documents.");
        }

        var digest = ChunkModelProfile.Fingerprint(w =>
        {
            w.Write(target.Recipe?.Hash ?? string.Empty);
            w.Write(request.Sources.Count);
            foreach (var source in request.Sources)
            {
                w.Write(source.Id);
            }

            foreach (var pair in docs.OrderBy(x => x.Key.Source, StringComparer.Ordinal)
                .ThenBy(x => x.Key.Id, StringComparer.Ordinal))
            {
                w.Write(pair.Key.Source);
                w.Write(pair.Key.Id);
                w.Write(pair.Value.Content.ToHex());
                w.Write(pair.Value.Recipe.ToHex());
            }
        });

        var free = Free(session);
        checked
        {
            var size = target.CollectionOptions.ChunkSize ?? 256;
            var vectors = ((chunks + size - 1) / size) * size * target.Options.Model.Dimensions * sizeof(float);
            var text = bytes * 2 + chunks * 256;
            var indexes = text + (1 << 20);
            var wal = vectors + text + indexes;
            var ready = available && free - request.ReserveBytes >= wal * 2;
            return new Inventory(new IndexPlan(request.Sources.Select(x => x.Id).ToArray(), docs.Count,
                target.EmbeddingIdentity!, available, vectors, text, indexes, wal, free, ready), digest, docs);
        }
    }

    private static long Free(Session session) =>
        new DriveInfo(Path.GetDirectoryName(Path.GetFullPath(session.Database.Path))!).AvailableFreeSpace;

    /// <summary>Start or resume an isolated build. Await success for the committed generation.</summary>
    public async Task<IndexGeneration> RebuildAsync(IndexRebuild request, string? collectionName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = await StartAsync(collectionName, cancellationToken).ConfigureAwait(false);
        var control = _services.GetRequiredService<IngestionRunControl>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!control.BeginRebuild(stop))
        {
            throw Busy();
        }

        try
        {
            return await StageAsync(request, session, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            control.EndRebuild();
        }
    }

    private async Task<IndexGeneration> StageAsync(IndexRebuild request, Session session, CancellationToken ct)
    {
        using var writer = session.Writer();
        var rows = await session.RowsAsync(ct).ConfigureAwait(false);
        var active = Session.Active(rows);
        var pending = Session.Pending(rows);
        var id = pending?.Generation.Id ?? Guid.NewGuid().ToString("N");
        var target = session.Target(id, request.Profile);
        var inventory = await ScanAsync(session, active, target, request, ct).ConfigureAwait(false);
        if (!inventory.Plan.Ready)
        {
            throw Refuse("Verify the target model and free enough space for the index and WAL.");
        }

        var ddl = pending?.Ddl;
        var build = pending?.Generation ?? new IndexGeneration(id, target.CollectionName, request.Profile,
            "Building", active.Generation.Id, 0);
        if (pending is not null && (pending.Inventory != inventory.Digest
            || ddl != await session.DdlAsync(target, ct).ConfigureAwait(false)
            || pending.Identity != target.EmbeddingIdentity || build.Profile != request.Profile
            || build.PhysicalName != target.CollectionName || build.Predecessor != active.Generation.Id
            || build.CompletedSources > request.Sources.Count))
        {
            throw Refuse("Staging inputs changed. Explicitly discard the obsolete generation before restarting.");
        }

        target.Options.SkipUnchangedByTimestamp = false;
        target.CheckSpace = () =>
        {
            if (Free(session) - request.ReserveBytes < inventory.Plan.WalBytes)
            {
                throw Refuse("Insufficient remaining disk space for staging.");
            }
        };

        if (pending is null)
        {
            await session.Database.ExecuteInTransactionAsync(async (db, _, token) =>
            {
                if (await db.ScalarAsync<int>("SELECT count(*) FROM sqlite_schema WHERE name GLOB $prefix",
                    [new("$prefix", target.CollectionName + "*")], token).ConfigureAwait(false) != 0)
                {
                    throw IngestionStateStore.Incompatible();
                }

                foreach (var sql in session.Schema(target).BuildCreateSql())
                {
                    await db.ExecuteAsync(sql, cancellationToken: token).ConfigureAwait(false);
                }

                ddl = await session.DdlAsync(target, token, db).ConfigureAwait(false);
                RequireOne(await db.ExecuteAsync($"""
                    INSERT INTO "{session.Table}"(logical,id,physical,profile,identity,inventory,ddl,predecessor,state,has_fts)
                    SELECT logical,$id,$physical,$profile,$identity,$hash,$ddl,id,'Building',$fts
                    FROM "{session.Table}" WHERE logical=$name AND id=$old AND state='Active'
                    """, [new("$id", id), new("$physical", target.CollectionName), new("$profile", request.Profile),
                    new("$identity", target.EmbeddingIdentity), new("$hash", inventory.Digest), new("$ddl", ddl), new("$fts", target.FullTextTable is not null),
                    new("$name", session.Name), new("$old", active.Generation.Id)], token).ConfigureAwait(false));
                return true;
            }, ct).ConfigureAwait(false);
        }

        await session.State.ClaimAsync(target, ct).ConfigureAwait(false);
        request.Progress?.Report(build);
        for (var index = build.CompletedSources; index < request.Sources.Count; index++)
        {
            target.CheckSpace();
            var result = await Pipeline.RunCoreAsync(target, request.Sources[index],
                new IngestionRunOptions { ThrowOnCancellation = true, DeleteMissing = true }, ct).ConfigureAwait(false);
            if (result.Outcome != IngestionRunOutcome.Completed || result.DocumentsFailed != 0)
            {
                throw Refuse("Staging paused or a document failed. Correct the failure and resume with the same inputs.");
            }

            build = await CheckpointAsync(session, build, "Building", index + 1, ct).ConfigureAwait(false);
            request.Progress?.Report(build);
        }

        build = await CheckpointAsync(session, build, "Validating", build.CompletedSources, ct).ConfigureAwait(false);
        request.Progress?.Report(build);
        try
        {
            target.CheckSpace();
            await ValidateAsync(session, target, request, inventory, ct).ConfigureAwait(false);
            var final = await ScanAsync(session, active, target, request, ct).ConfigureAwait(false);
            if (final.Digest != inventory.Digest || !final.Plan.ModelAvailable
                || ddl != await session.DdlAsync(target, ct).ConfigureAwait(false))
            {
                throw Refuse("The source snapshot or target model changed during staging.");
            }

            target.CheckSpace();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await CheckpointAsync(session, build, "Building", 0, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return await PublishAsync(session, active.Generation, build, ct).ConfigureAwait(false);
    }

    private static async Task<IndexGeneration> CheckpointAsync(Session session, IndexGeneration generation,
        string state, int count, CancellationToken ct)
    {
        using var db = await session.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        RequireOne(await db.ExecuteAsync($"""
            UPDATE "{session.Table}" SET state=$next,completed=$count
            WHERE logical=$name AND id=$id AND state=$old AND completed=$previous
            """, [new("$next", state), new("$count", count), new("$name", session.Name), new("$id", generation.Id),
            new("$old", generation.State), new("$previous", generation.CompletedSources)], ct).ConfigureAwait(false));
        return generation with { State = state, CompletedSources = count };
    }
}
