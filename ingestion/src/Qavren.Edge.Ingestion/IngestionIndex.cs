using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Sqlite;
using Qavren.Edge.VectorData;

namespace Qavren.Edge.Ingestion;

/// <summary>Resolves logical ingestion reads and coordinates opt-in, file-backed generation changes.</summary>
public sealed partial class IngestionIndex
{
    private readonly IServiceProvider _services;

    internal IngestionIndex(IServiceProvider services) => _services = services;

    /// <summary>Pin the current physical collection and model until the returned snapshot is disposed.</summary>
    public async Task<IndexSnapshot> OpenAsync(string? collectionName = null, CancellationToken cancellationToken = default)
    {
        var session = await StartAsync(collectionName, cancellationToken, requireManaged: false).ConfigureAwait(false);
        var lease = session.Reader();
        try
        {
            var active = await session.ActiveAsync(cancellationToken).ConfigureAwait(false);
            var registration = await session.ResolveAsync(active, cancellationToken).ConfigureAwait(false);
            return new IndexSnapshot(active.Generation, session.Collection(registration), lease);
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    /// <summary>Inspect active, pending and retained generations without loading any model.</summary>
    public async Task<IReadOnlyList<IndexGeneration>> ListAsync(
        string? collectionName = null, CancellationToken cancellationToken = default)
    {
        var session = await StartAsync(collectionName, cancellationToken).ConfigureAwait(false);
        var rows = await session.RowsAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(row => row.Generation).ToArray();
    }

    private async Task<Session> StartAsync(string? name, CancellationToken ct, bool requireManaged = true)
    {
        var registration = _services.GetRequiredService<IngestionRegistry>().Resolve(name);
        if (requireManaged && !registration.Managed)
        {
            throw Refuse("Register AddIndexMigrations before rebuilding the index.");
        }

        await _services.GetRequiredService<IEdgeHost>().EnsureStartedAsync(ct).ConfigureAwait(false);
        return new Session(_services, registration);
    }

    private static EdgeIngestionException Refuse(string reason) =>
        new(EdgeErrorCode.IngestionRunAborted, reason) { Remediation = reason };

    private static EdgeIngestionException Busy() =>
        new(EdgeErrorCode.IngestionRunAlreadyActive, "The index is in use or has an unfinished rebuild.")
        { Remediation = "Retry after resume, after the current operation ends, or after finishing or discarding staging." };

    internal sealed record Row(IndexGeneration Generation, string? Identity, string? Inventory, string? Ddl);

    internal sealed class Session(IServiceProvider services, IngestionRegistration logical)
    {
        internal IEdgeDatabase Database { get; } = services.GetRequiredKeyedService<IEdgeDatabase>(logical.Options.DatabaseName);
        internal string Name => logical.CollectionName;
        internal string Table => logical.Options.StateTablePrefix + "_generation";
        internal IngestionStateStore State => new(Database, logical.Options.StateTablePrefix);

        // Readers coexist with publication. Only destructive maintenance needs both exclusive handles.
        internal FileStream? Reader() => logical.Managed ? Lease("readers", FileShare.ReadWrite) : null;
        internal FileStream Writer() => Lease("writer", FileShare.None);
        internal FileStream Maintenance() => Lease("readers", FileShare.None);

        private FileStream Lease(string kind, FileShare share)
        {
            if (Database.Path == ":memory:")
            {
                throw Refuse("Generation changes require a local file-backed database.");
            }

            try
            {
                return new FileStream(Database.Path + ".qedge-" + kind, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
            }
            catch (IOException)
            {
                throw Busy();
            }
        }

        internal async Task<IReadOnlyList<Row>> RowsAsync(CancellationToken ct)
        {
            using var db = await Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            var rows = await db.QueryAsync($"""
                SELECT id,physical,profile,state,predecessor,completed,identity,inventory,ddl
                FROM "{Table}" WHERE logical=$name ORDER BY rowid
                """, r => new Row(new IndexGeneration(r.GetString(0), r.GetString(1), Text(r, 2),
                    r.GetString(3), Text(r, 4), r.GetInt32(5)), Text(r, 6), Text(r, 7), Text(r, 8)),
                [new("$name", Name)], ct).ConfigureAwait(false);

            foreach (var row in rows)
            {
                var generation = row.Generation;
                if (generation.Id == "original" ? generation.PhysicalName != Name || generation.Profile is not null
                    : !Guid.TryParseExact(generation.Id, "N", out _) || generation.PhysicalName != "qgi_" + generation.Id)
                {
                    throw IngestionStateStore.Incompatible();
                }
            }

            return rows;

            static string? Text(SqliteDataReader reader, int column) =>
                reader.IsDBNull(column) ? null : reader.GetString(column);
        }

        internal async Task<Row> ActiveAsync(CancellationToken ct)
        {
            if (!logical.Managed)
            {
                return new Row(new IndexGeneration("original", Name, null, "Active", null, 0), null, null, null);
            }

            var rows = await RowsAsync(ct).ConfigureAwait(false);
            return Active(rows);
        }

        internal static Row Active(IReadOnlyList<Row> rows) =>
            rows.SingleOrDefault(row => row.Generation.State == "Active") ?? throw IngestionStateStore.Incompatible();

        internal static Row? Pending(IReadOnlyList<Row> rows) =>
            rows.SingleOrDefault(row => row.Generation.State is "Building" or "Validating");

        internal async Task<IngestionRegistration> WritableAsync(CancellationToken ct)
        {
            var rows = await RowsAsync(ct).ConfigureAwait(false);
            if (Pending(rows) is not null)
            {
                throw Busy();
            }

            var active = Active(rows);
            var registration = await ResolveAsync(active, ct).ConfigureAwait(false);
            if (active.Generation.Predecessor is not null)
            {
                // Invalidate rollback before the first possible write, even if the run is interrupted.
                using var db = await Database.OpenConnectionAsync(ct).ConfigureAwait(false);
                RequireOne(await db.ExecuteAsync(
                    $"""UPDATE "{Table}" SET predecessor=NULL WHERE logical=$name AND state='Active' AND id=$id""",
                    [new("$name", Name), new("$id", active.Generation.Id)], ct).ConfigureAwait(false));
            }

            return registration;
        }

        internal async Task<IngestionRegistration> ResolveAsync(Row row, CancellationToken ct)
        {
            if (row.Generation.Id == "original")
            {
                if (logical.Managed)
                {
                    if ((logical.Tokenizer is null && logical.ResolveTokenizerAsync is null)
                        || IngestionServiceResolution.FindGenerator(services, logical.Options.StoreName) is null)
                    {
                        throw Unavailable();
                    }

                    await State.CanSearchAsync(logical, ct).ConfigureAwait(false);
                }

                return logical;
            }

            var target = Target(row.Generation.Id, row.Generation.Profile ?? throw Unavailable());
            if (target.EmbeddingIdentity != row.Identity
                || await DdlAsync(target, ct).ConfigureAwait(false) != row.Ddl)
            {
                throw IngestionStateStore.Incompatible();
            }

            if (!await target.Profile!.IsAvailableAsync(ct).ConfigureAwait(false))
            {
                throw Unavailable();
            }

            if (!await State.CanSearchAsync(target, ct).ConfigureAwait(false))
            {
                throw IngestionStateStore.Incompatible();
            }

            return target;
        }

        private static EdgeIngestionException Unavailable() =>
            new(EdgeErrorCode.IngestionEmbeddingGeneratorMissing, "The generation's matching model is unavailable.")
            { Remediation = "Restore the keyed profile and verified local model for this generation." };

        internal IngestionRegistration Target(string id, string key)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            var profile = services.GetKeyedService<IndexProfile>(key) ?? throw Unavailable();
            var model = profile.Model;
            var options = logical.Options.ForGeneration("qgi_" + id, model);
            var identity = model.Identity(model.Dimensions, options.DistanceFunction)
                ?? throw Refuse("Set an explicit embedding revision for the rebuild.");
            var generator = profile.Generator;
            var query = generator.GetService(typeof(IEmbeddingGenerator), EdgeVectorData.QueryGeneratorServiceKey)
                as IEmbeddingGenerator ?? generator;
            CheckDimensions(generator, model.Dimensions);
            CheckDimensions(query, model.Dimensions);
            var shape = logical.CollectionOptions;
            var settings = CollectionShapeProjection.ToStoreOptions(shape, options.FullTextRemoveDiacritics);
            settings.KeywordCombinator = shape.KeywordCombinator ?? settings.KeywordCombinator;
            if (shape.Rrf is { } rrf)
            {
                settings.Rrf.K = rrf.K;
                settings.Rrf.CandidateMultiplier = rrf.CandidateMultiplier;
                settings.Rrf.VectorWeight = rrf.VectorWeight;
                settings.Rrf.KeywordWeight = rrf.KeywordWeight;
            }

            var definition = IngestionSchema.BuildDefinition(model.Dimensions, options.DistanceFunction, options.FullTextIndexed);
            var registration = new IngestionRegistration(options, definition, shape, logical.MigrationVersion)
            {
                Profile = profile,
                ResolveTokenizerAsync = profile.ResolveTokenizerAsync,
                PhysicalStore = new EdgeVectorStore(Database, settings, generator, query),
                Chunkers = logical.Chunkers,
                EmbeddingIdentity = identity,
            };
            var schema = Schema(registration);
            registration.DataTable = schema.DataTable;
            registration.VectorTable = schema.VectorTable;
            registration.FullTextTable = schema.FullTextTable;
            return registration;

            static void CheckDimensions(IEmbeddingGenerator generator, int expected)
            {
                if (generator is not IEmbeddingGenerator<string, Embedding<float>>
                    || (generator.GetService(typeof(EmbeddingGeneratorMetadata)) is EmbeddingGeneratorMetadata metadata
                        && metadata.DefaultModelDimensions is { } width && width != expected))
                {
                    throw IngestionStateStore.Incompatible();
                }
            }
        }

        internal EdgeDynamicVectorStoreCollection Collection(IngestionRegistration registration)
        {
            var store = registration.PhysicalStore ?? services.GetRequiredKeyedService<EdgeVectorStore>(registration.Options.StoreName);
            if (!ReferenceEquals(store.GetService(typeof(IEdgeDatabase)), Database))
            {
                throw IngestionStateStore.Incompatible();
            }

            return store.GetDynamicCollection(registration.CollectionName, registration.Definition);
        }

        internal EdgeVectorSchema Schema(IngestionRegistration registration)
        {
            using var collection = Collection(registration);
            return (EdgeVectorSchema)collection.GetService(typeof(EdgeVectorSchema))!;
        }

        internal async Task<string> DdlAsync(IngestionRegistration registration, CancellationToken ct,
            SqliteConnection? transactionConnection = null)
        {
            using var opened = transactionConnection is null ? await Database.OpenConnectionAsync(ct).ConfigureAwait(false) : null;
            var rows = await (transactionConnection ?? opened!).QueryAsync("""
                SELECT name,coalesce(sql,'') FROM sqlite_schema
                WHERE tbl_name GLOB $prefix ORDER BY name
                """, r => (Name: r.GetString(0), Sql: r.GetString(1)), [new("$prefix", registration.CollectionName + "*")], ct)
                .ConfigureAwait(false);
            return ChunkModelProfile.Fingerprint(w =>
            {
                foreach (var sql in Schema(registration).BuildCreateSql())
                {
                    w.Write(sql);
                }

                foreach (var row in rows)
                {
                    w.Write(row.Name);
                    w.Write(row.Sql);
                }
            });
        }
    }

    private static void RequireOne(int count)
    {
        if (count != 1)
        {
            throw IngestionStateStore.Incompatible();
        }
    }
}
