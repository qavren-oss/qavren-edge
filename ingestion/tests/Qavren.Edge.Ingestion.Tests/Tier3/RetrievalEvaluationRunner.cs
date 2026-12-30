using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Ingestion.Onnx;
using Qavren.Edge.Ingestion.Tests.Evaluation;
using Qavren.Edge.Ingestion.Tests.Integration;
using Qavren.Edge.Onnx;
using Qavren.Edge.Sqlite;
using Qavren.Edge.Sqlite.Native;
using Qavren.Edge.VectorData;

namespace Qavren.Edge.Ingestion.Tests.Tier3;

/// <summary>Search mode evaluated by <see cref="RetrievalEvaluationRunner"/>.</summary>
internal enum EvalSearchMode
{
    Vector,
    Hybrid,
}

/// <summary>Definition of one comparable configuration in a retrieval evaluation matrix.</summary>
internal sealed record RetrievalEvalConfigSpec(
    string ConfigId,
    EmbeddingPreset Preset,
    string? StagedDirectory,
    string ChunkerId,
    EvalSearchMode SearchMode,
    int TopK = 5,
    int RrfK = 60,
    double VectorWeight = 1.0,
    double KeywordWeight = 1.0,
    int CandidateMultiplier = 4,
    string? SkipReason = null,
    bool StudyNomic512 = false)
{
    public int Dimensions => StudyNomic512 ? 512 : Preset.Dimensions;

    public EdgeBuilder RegisterModel(EdgeBuilder edge, IEdgeModelPaths paths) =>
        edge.AddOnnxEmbeddings(o =>
        {
            if (StudyNomic512 && Preset.Manifest != EmbeddingPresets.NomicEmbedTextV15Int8.Manifest)
            {
                throw new InvalidOperationException("Only the pinned Nomic graph is eligible for the width study.");
            }

            o.Preset = StudyNomic512 ? Preset with { Normalize = false } : Preset;
            o.ModelSource = new FileOnnxModelSource(paths, StagedDirectory!);
        }, pipeline =>
        {
            if (StudyNomic512)
            {
                pipeline.Use(inner => new NomicStudyGenerator(inner));
            }
        });
}

/// <summary>Recorded metadata and outcomes for one configuration in the matrix.</summary>
internal sealed record RetrievalConfigRunReport(
    string ConfigId,
    string Status,
    string? SkipReason,
    string PresetId,
    string ManifestRevision,
    string? ModelIdentity,
    string? EmbeddingRevision,
    string? RecipeHashHex,
    int Dimensions,
    string DistanceFunction,
    string QueryPrefix,
    string DocumentPrefix,
    string ChunkerId,
    bool FullTextIndexed,
    int FullTextRemoveDiacritics,
    string SearchMode,
    int TopK,
    int CandidateDepth,
    string WeightsDescriptor,
    long IndexBytes,
    int IndexedChunks,
    long EmbeddedTokens,
    double ColdQueryLatencyMs,
    double WarmMeanQueryLatencyMs,
    double WarmP50QueryLatencyMs,
    double WarmP95QueryLatencyMs,
    long ManagedAllocatedBytes,
    long TotalCommittedHeapBytes,
    CorpusEvaluationSummary? Summary);

/// <summary>Full privacy-safe evaluation report across all configurations and paired comparisons.</summary>
internal sealed record RetrievalEvaluationReport(
    string FixtureRevision,
    string Commit,
    string HostDescriptor,
    int Seed,
    int K,
    string AveragingRule,
    int AnswerableDenominator,
    int DevAnswerableDenominator,
    int HeldOutAnswerableDenominator,
    int NoAnswerDenominator,
    IReadOnlyList<RetrievalConfigRunReport> Configurations,
    IReadOnlyList<PairedRunComparison> Comparisons);

/// <summary>
/// Executes comparable local-only retrieval evaluation runs over <see cref="RetrievalEvalCorpus"/>
/// and writes a privacy-safe JSON artifact without document text, query text, or local file paths.
/// </summary>
internal static class RetrievalEvaluationRunner
{
    private const int FixedSeed = 20261226;
    private const int MaxKeywords = 8;

    private static readonly MethodInfo DictionaryGetItem =
        typeof(Dictionary<string, object?>).GetProperty("Item")!.GetMethod!;

    private static readonly MethodInfo EnumerableContainsString =
        ((MethodCallExpression)((Expression<Func<IEnumerable<string>, string, bool>>)((items, value) => items.Contains(value))).Body).Method;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "are", "but", "not", "you", "your", "was", "were", "with", "that",
        "this", "these", "those", "from", "into", "how", "what", "when", "where", "which", "who",
        "why", "can", "does", "did", "has", "have", "had", "its", "our", "out", "about",
    };

    internal static IReadOnlyList<RetrievalEvalConfigSpec> BuildDefaultMatrix(
        string stagedMiniLmDirectory,
        string? stagedNomicDirectory = null,
        int topK = 5) =>
    [
        new("plain-vector", EmbeddingPresets.MiniLmL6V2Int8, stagedMiniLmDirectory, ChunkerIds.Plain, EvalSearchMode.Vector, TopK: topK),
        new("plain-hybrid", EmbeddingPresets.MiniLmL6V2Int8, stagedMiniLmDirectory, ChunkerIds.Plain, EvalSearchMode.Hybrid, TopK: topK),
        new("heading-vector", EmbeddingPresets.MiniLmL6V2Int8, stagedMiniLmDirectory, ChunkerIds.MarkdownHeading, EvalSearchMode.Vector, TopK: topK),
        new("heading-hybrid", EmbeddingPresets.MiniLmL6V2Int8, stagedMiniLmDirectory, ChunkerIds.MarkdownHeading, EvalSearchMode.Hybrid, TopK: topK),
        new(
            "alternate-preset-nomic-v15-int8",
            EmbeddingPresets.NomicEmbedTextV15Int8,
            stagedNomicDirectory,
            ChunkerIds.MarkdownHeading,
            EvalSearchMode.Hybrid,
            TopK: topK,
            SkipReason: string.IsNullOrWhiteSpace(stagedNomicDirectory) || !Directory.Exists(stagedNomicDirectory)
                ? "QAVREN_EDGE_NOMIC_MODEL_DIR is not staged on this lane."
                : null),
    ];

    internal static async Task<RetrievalEvaluationReport> RunMatrixAsync(
        RetrievalEvalCorpus corpus,
        IReadOnlyList<RetrievalEvalConfigSpec> specs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        ArgumentNullException.ThrowIfNull(specs);

        var topK = specs.Count > 0 ? specs[0].TopK : 5;
        var reports = new List<RetrievalConfigRunReport>(specs.Count);

        foreach (var spec in specs)
        {
            if (spec.SkipReason is not null || string.IsNullOrWhiteSpace(spec.StagedDirectory))
            {
                reports.Add(CreateSkippedReport(spec));
                continue;
            }

            var completed = await RunSingleConfigurationAsync(corpus, spec, cancellationToken).ConfigureAwait(false);
            reports.Add(completed);
        }

        var completedById = reports
            .Where(r => r.Summary is not null)
            .ToDictionary(r => r.ConfigId, r => r.Summary!, StringComparer.Ordinal);

        var comparisons = new List<PairedRunComparison>();
        AddComparisonIfPresent(comparisons, completedById, "plain-vector", "heading-vector", "dev");
        AddComparisonIfPresent(comparisons, completedById, "plain-vector", "plain-hybrid", "dev");
        AddComparisonIfPresent(comparisons, completedById, "heading-vector", "heading-hybrid", "dev");
        AddComparisonIfPresent(comparisons, completedById, "plain-vector", "heading-hybrid", "dev");
        AddComparisonIfPresent(comparisons, completedById, "plain-vector", "heading-hybrid", "held_out");
        AddComparisonIfPresent(comparisons, completedById, "plain-vector", "heading-hybrid", "all");

        var answerableCount = corpus.Queries.Count(q => q.Answerable);
        var devAnswerable = corpus.Queries.Count(q => q.Answerable && q.Split == "dev");
        var heldOutAnswerable = corpus.Queries.Count(q => q.Answerable && q.Split == "held_out");
        var noAnswerCount = corpus.Queries.Count(q => !q.Answerable);

        return new RetrievalEvaluationReport(
            FixtureRevision: corpus.Revision,
            Commit: ResolveCommit(),
            HostDescriptor: BuildHostDescriptor(),
            Seed: FixedSeed,
            K: topK,
            AveragingRule: RetrievalScorer.MacroAveragingRule,
            AnswerableDenominator: answerableCount,
            DevAnswerableDenominator: devAnswerable,
            HeldOutAnswerableDenominator: heldOutAnswerable,
            NoAnswerDenominator: noAnswerCount,
            Configurations: reports,
            Comparisons: comparisons);
    }

    internal static string SerializeReportJson(RetrievalEvaluationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("fixtureRevision", report.FixtureRevision);
            writer.WriteString("commit", report.Commit);
            writer.WriteString("host", report.HostDescriptor);
            writer.WriteNumber("seed", report.Seed);
            writer.WriteNumber("k", report.K);
            writer.WriteString("averagingRule", report.AveragingRule);
            writer.WriteNumber("answerableDenominator", report.AnswerableDenominator);
            writer.WriteNumber("devAnswerableDenominator", report.DevAnswerableDenominator);
            writer.WriteNumber("heldOutAnswerableDenominator", report.HeldOutAnswerableDenominator);
            writer.WriteNumber("noAnswerDenominator", report.NoAnswerDenominator);

            writer.WriteStartArray("configurations");
            foreach (var cfg in report.Configurations)
            {
                WriteConfiguration(writer, cfg);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("comparisons");
            foreach (var cmp in report.Comparisons)
            {
                WriteComparison(writer, cmp);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<RetrievalConfigRunReport> RunSingleConfigurationAsync(
        RetrievalEvalCorpus corpus,
        RetrievalEvalConfigSpec spec,
        CancellationToken cancellationToken)
    {
        var root = IntegrationHost.NewRoot();
        Directory.CreateDirectory(root);
        var dbDirectory = Path.Combine(root, spec.ConfigId);
        Directory.CreateDirectory(dbDirectory);
        var modelPaths = new EvalModelPaths(root);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEdgePaths>(new EvalPaths(dbDirectory));
        services.AddQavrenEdge(edge => spec.RegisterModel(edge.UseModelPaths(modelPaths), modelPaths)
            .UseSqliteNative()
            .AddSqlite(o =>
            {
                o.DatabaseName = "eval.db";
                o.Directory = dbDirectory;
            })
            .AddVectorStore(o =>
            {
                o.Rrf.K = spec.RrfK;
                o.Rrf.VectorWeight = spec.VectorWeight;
                o.Rrf.KeywordWeight = spec.KeywordWeight;
                o.Rrf.CandidateMultiplier = spec.CandidateMultiplier;
            })
            .AddIngestion(
                migrationVersion: 1,
                configure: o =>
                {
                    o.CollectionName = "chunks";
                    o.Dimensions = spec.Dimensions;
                    o.ChunkerId = spec.ChunkerId;
                    o.FullTextIndexed = true;
                })
            .AddOnnxIngestion());

        try
        {
            using var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<IEdgeHost>().EnsureStartedAsync(cancellationToken).ConfigureAwait(false);

            var pipeline = provider.GetRequiredService<IIngestionPipeline>();
            var totalChunks = 0;
            long totalTokens = 0;

            foreach (var sourceGroup in corpus.Documents.GroupBy(d => d.SourceId, StringComparer.Ordinal))
            {
                var items = sourceGroup.Select(d =>
                {
                    var bytes = Encoding.UTF8.GetBytes(d.RawText);
                    return new DocumentSourceItem(
                        d.DocumentId,
                        d.MediaType,
                        _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)),
                        SizeBytes: bytes.Length);
                }).ToList();

                var run = await pipeline
                    .RunAsync(IngestionSource.Items(items, sourceGroup.Key), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (run.Outcome != IngestionRunOutcome.Completed || run.DocumentsFailed > 0)
                {
                    throw new InvalidOperationException(
                        $"Ingestion failed for config '{spec.ConfigId}' source '{sourceGroup.Key}': outcome={run.Outcome}, failures={run.DocumentsFailed}.");
                }

                totalChunks += run.ChunksAdded;
                totalTokens += run.TokensEmbedded;
            }

            var indexBytes = await CheckpointAndMeasureDatabaseBytesAsync(
                provider.GetRequiredService<IEdgeDatabase>(),
                Path.Combine(dbDirectory, "eval.db"),
                cancellationToken).ConfigureAwait(false);

            var registry = provider.GetRequiredService<IngestionRegistry>();
            var registration = registry.Resolve("chunks");
            var recipe = registration.Recipe
                ?? throw new InvalidOperationException($"Recipe was not frozen for '{spec.ConfigId}'.");

            var store = provider.GetRequiredService<VectorStore>();
            var collection = store.GetDynamicCollection(
                "chunks",
                IngestionSchema.BuildDefinition(spec.Dimensions, DistanceFunction.CosineDistance, fullTextIndexed: true));

            var allocBefore = GC.GetTotalAllocatedBytes(precise: false);

            // Cold query measurement: first query before warm loop.
            var firstAnswerable = corpus.Queries.First(q => q.Answerable);
            var coldStart = Stopwatch.GetTimestamp();
            _ = await ExecuteSearchAsync(collection, firstAnswerable, spec, cancellationToken).ConfigureAwait(false);
            var coldLatencyMs = Stopwatch.GetElapsedTime(coldStart).TotalMilliseconds;

            // Warm query evaluation across the identical query set.
            var hitsByQueryId = new Dictionary<string, IReadOnlyList<RetrievedHit>>(corpus.Queries.Count, StringComparer.Ordinal);
            var warmLatencies = new List<double>(corpus.Queries.Count);

            foreach (var query in corpus.Queries)
            {
                var qStart = Stopwatch.GetTimestamp();
                var hits = await ExecuteSearchAsync(collection, query, spec, cancellationToken).ConfigureAwait(false);
                var elapsedMs = Stopwatch.GetElapsedTime(qStart).TotalMilliseconds;

                hitsByQueryId[query.Id] = hits;
                if (query.Scope is not { IsEmpty: true })
                {
                    warmLatencies.Add(elapsedMs);
                }
            }

            var allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBefore);
            var committedHeap = GC.GetGCMemoryInfo().TotalCommittedBytes;

            var policy = spec.SearchMode == EvalSearchMode.Vector
                ? new NoAnswerPolicy("cosine-distance<=0.45", RetrievalScorePolarity.DistanceLowerIsBetter, 0.45)
                : new NoAnswerPolicy("rrf-score>=0.025", RetrievalScorePolarity.RelevanceHigherIsBetter, 0.025);

            var summary = RetrievalScorer.ScoreCorpus(spec.ConfigId, corpus, hitsByQueryId, spec.TopK, policy);
            warmLatencies.Sort();

            var candidateDepth = spec.SearchMode == EvalSearchMode.Hybrid
                ? Math.Min(RrfDefaults.MaxCandidateCount, spec.TopK * spec.CandidateMultiplier)
                : spec.TopK;

            var weightsDesc = spec.SearchMode == EvalSearchMode.Hybrid
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "rrf(k={0},vec={1:F2},fts={2:F2})",
                    spec.RrfK,
                    spec.VectorWeight,
                    spec.KeywordWeight)
                : "knn-only";

            return new RetrievalConfigRunReport(
                ConfigId: spec.ConfigId,
                Status: "completed",
                SkipReason: null,
                PresetId: spec.Preset.Id,
                ManifestRevision: spec.Preset.Manifest.HuggingFaceRevision ?? "local",
                ModelIdentity: recipe.EmbeddingIdentity,
                EmbeddingRevision: registration.Options.Model.EmbeddingRevision,
                RecipeHashHex: recipe.Hash,
                Dimensions: spec.Dimensions,
                DistanceFunction: DistanceFunction.CosineDistance,
                QueryPrefix: registration.Options.Model.QueryPrefix ?? string.Empty,
                DocumentPrefix: registration.Options.Model.DocumentPrefix ?? string.Empty,
                ChunkerId: spec.ChunkerId,
                FullTextIndexed: registration.Options.FullTextIndexed,
                FullTextRemoveDiacritics: registration.Options.FullTextRemoveDiacritics,
                SearchMode: spec.SearchMode == EvalSearchMode.Vector ? "vector" : "hybrid",
                TopK: spec.TopK,
                CandidateDepth: candidateDepth,
                WeightsDescriptor: weightsDesc,
                IndexBytes: indexBytes,
                IndexedChunks: totalChunks,
                EmbeddedTokens: totalTokens,
                ColdQueryLatencyMs: coldLatencyMs,
                WarmMeanQueryLatencyMs: warmLatencies.Count == 0 ? 0.0 : warmLatencies.Average(),
                WarmP50QueryLatencyMs: Percentile(warmLatencies, 0.50),
                WarmP95QueryLatencyMs: Percentile(warmLatencies, 0.95),
                ManagedAllocatedBytes: allocDelta,
                TotalCommittedHeapBytes: committedHeap,
                Summary: summary);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            IntegrationHost.DeleteRoot(root);
        }
    }

    private static async Task<IReadOnlyList<RetrievedHit>> ExecuteSearchAsync(
        VectorStoreCollection<object, Dictionary<string, object?>> collection,
        RetrievalEvalQuery query,
        RetrievalEvalConfigSpec spec,
        CancellationToken cancellationToken)
    {
        if (query.Scope is { IsEmpty: true })
        {
            return [];
        }

        var filter = BuildDynamicScopeFilter(query.Scope);

        List<VectorSearchResult<Dictionary<string, object?>>> rawResults;
        if (spec.SearchMode == EvalSearchMode.Vector)
        {
            var options = new VectorSearchOptions<Dictionary<string, object?>>
            {
                Filter = filter,
            };

            rawResults = await collection
                .SearchAsync(query.Text, spec.TopK, options, cancellationToken)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var keywords = ExtractAlphanumericKeywords(query.Text);
            var options = new EdgeHybridSearchOptions<Dictionary<string, object?>>
            {
                AdditionalProperty = r => r[IngestionColumns.Text],
                Filter = filter,
                RrfK = spec.RrfK,
                VectorWeight = spec.VectorWeight,
                KeywordWeight = spec.KeywordWeight,
                CandidateCount = Math.Min(RrfDefaults.MaxCandidateCount, spec.TopK * spec.CandidateMultiplier),
            };

            var hybrid = (IKeywordHybridSearchable<Dictionary<string, object?>>)collection;
            rawResults = await hybrid
                .HybridSearchAsync(query.Text, keywords, spec.TopK, options, cancellationToken)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var hits = new List<RetrievedHit>(rawResults.Count);
        foreach (var item in rawResults)
        {
            var chunk = IngestedChunk.FromRecord(item.Record);
            hits.Add(new RetrievedHit(
                chunk.SourceId,
                chunk.DocumentId,
                chunk.Text,
                chunk.Ordinal,
                item.Score ?? 0.0));
        }

        return hits;
    }

    private static Expression<Func<Dictionary<string, object?>, bool>>? BuildDynamicScopeFilter(
        RetrievalEvalScope? scope)
    {
        if (scope is null)
        {
            return null;
        }

        var param = Expression.Parameter(typeof(Dictionary<string, object?>), "r");
        Expression? predicate = null;

        var sourceAccess = Expression.Convert(
            Expression.Call(param, DictionaryGetItem, Expression.Constant(IngestionColumns.SourceId)),
            typeof(string));

        if (scope.SourceIds is { Count: > 0 } sourceIds)
        {
            Expression sourcePredicate = sourceIds.Count == 1
                ? Expression.Equal(sourceAccess, Expression.Constant(sourceIds[0]))
                : Expression.Call(
                    null,
                    EnumerableContainsString,
                    Expression.Constant(sourceIds.ToArray()),
                    sourceAccess);

            predicate = sourcePredicate;
        }

        if (scope.Documents is { Count: > 0 } docs)
        {
            var docAccess = Expression.Convert(
                Expression.Call(param, DictionaryGetItem, Expression.Constant(IngestionColumns.DocumentId)),
                typeof(string));

            Expression? docsOr = null;
            foreach (var doc in docs)
            {
                var pair = Expression.AndAlso(
                    Expression.Equal(sourceAccess, Expression.Constant(doc.SourceId)),
                    Expression.Equal(docAccess, Expression.Constant(doc.DocumentId)));

                docsOr = docsOr is null ? pair : Expression.OrElse(docsOr, pair);
            }

            predicate = predicate is null ? docsOr : Expression.AndAlso(predicate, docsOr!);
        }

        return predicate is null
            ? null
            : Expression.Lambda<Func<Dictionary<string, object?>, bool>>(predicate, param);
    }

    private static List<string> ExtractAlphanumericKeywords(string query)
    {
        var keywords = new List<string>(MaxKeywords);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var start = -1;

        for (var i = 0; i <= query.Length; i++)
        {
            var isWord = i < query.Length && char.IsLetterOrDigit(query[i]);
            if (isWord)
            {
                if (start < 0)
                {
                    start = i;
                }

                continue;
            }

            if (start < 0)
            {
                continue;
            }

            var term = query[start..i];
            start = -1;

            if (term.Length < 3 || StopWords.Contains(term) || !seen.Add(term))
            {
                continue;
            }

            keywords.Add(term);
            if (keywords.Count == MaxKeywords)
            {
                break;
            }
        }

        return keywords;
    }

    private static async Task<long> CheckpointAndMeasureDatabaseBytesAsync(
        IEdgeDatabase database,
        string dbFilePath,
        CancellationToken cancellationToken)
    {
        var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        long bytes = 0;
        if (File.Exists(dbFilePath))
        {
            bytes += new FileInfo(dbFilePath).Length;
        }

        var walPath = dbFilePath + "-wal";
        if (File.Exists(walPath))
        {
            bytes += new FileInfo(walPath).Length;
        }

        return bytes;
    }

    private static RetrievalConfigRunReport CreateSkippedReport(RetrievalEvalConfigSpec spec) =>
        new(
            ConfigId: spec.ConfigId,
            Status: "skipped",
            SkipReason: spec.SkipReason ?? "Model input directory not provided.",
            PresetId: spec.Preset.Id,
            ManifestRevision: spec.Preset.Manifest.HuggingFaceRevision ?? "local",
            ModelIdentity: null,
            EmbeddingRevision: null,
            RecipeHashHex: null,
            Dimensions: spec.Dimensions,
            DistanceFunction: DistanceFunction.CosineDistance,
            QueryPrefix: spec.Preset.QueryPrefix ?? string.Empty,
            DocumentPrefix: spec.Preset.DocumentPrefix ?? string.Empty,
            ChunkerId: spec.ChunkerId,
            FullTextIndexed: true,
            FullTextRemoveDiacritics: 2,
            SearchMode: spec.SearchMode == EvalSearchMode.Vector ? "vector" : "hybrid",
            TopK: spec.TopK,
            CandidateDepth: spec.SearchMode == EvalSearchMode.Hybrid ? spec.TopK * spec.CandidateMultiplier : spec.TopK,
            WeightsDescriptor: "skipped",
            IndexBytes: 0,
            IndexedChunks: 0,
            EmbeddedTokens: 0,
            ColdQueryLatencyMs: 0,
            WarmMeanQueryLatencyMs: 0,
            WarmP50QueryLatencyMs: 0,
            WarmP95QueryLatencyMs: 0,
            ManagedAllocatedBytes: 0,
            TotalCommittedHeapBytes: 0,
            Summary: null);

    private static void AddComparisonIfPresent(
        List<PairedRunComparison> comparisons,
        Dictionary<string, CorpusEvaluationSummary> completedById,
        string baselineId,
        string candidateId,
        string split)
    {
        if (completedById.TryGetValue(baselineId, out var baseline)
            && completedById.TryGetValue(candidateId, out var candidate))
        {
            comparisons.Add(RetrievalScorer.Compare(baseline, candidate, split));
        }
    }

    private static double Percentile(List<double> sorted, double quantile)
    {
        if (sorted.Count == 0)
        {
            return 0.0;
        }

        var index = (int)Math.Ceiling(quantile * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    private static string ResolveCommit()
    {
        var envCommit = Environment.GetEnvironmentVariable("GITHUB_SHA")
            ?? Environment.GetEnvironmentVariable("QAVREN_EDGE_COMMIT");
        if (!string.IsNullOrWhiteSpace(envCommit))
        {
            return envCommit.Length > 12 ? envCommit[..12] : envCommit;
        }

        var infoVersion = typeof(IIngestionPipeline).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var plus = infoVersion.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0 && plus + 1 < infoVersion.Length)
            {
                var sha = infoVersion[(plus + 1)..];
                return sha.Length > 12 ? sha[..12] : sha;
            }
        }

        return "local";
    }

    private static string BuildHostDescriptor()
    {
        var flags = new List<string>();
        if (Avx2.IsSupported)
        {
            flags.Add("avx2");
        }

        if (Avx512BW.IsSupported)
        {
            flags.Add("avx512bw");
        }

        if (AdvSimd.IsSupported)
        {
            flags.Add("neon");
        }

        var flagText = flags.Count == 0 ? "scalar" : string.Join('+', flags);
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}; arch={1}; cores={2}; simd={3}; dotnet={4}",
            RuntimeInformation.OSDescription.Trim(),
            RuntimeInformation.ProcessArchitecture,
            Environment.ProcessorCount,
            flagText,
            Environment.Version);
    }

    private static void WriteConfiguration(Utf8JsonWriter writer, RetrievalConfigRunReport cfg)
    {
        writer.WriteStartObject();
        writer.WriteString("configId", cfg.ConfigId);
        writer.WriteString("status", cfg.Status);
        if (cfg.SkipReason is not null)
        {
            writer.WriteString("skipReason", cfg.SkipReason);
        }

        writer.WriteString("presetId", cfg.PresetId);
        writer.WriteString("manifestRevision", cfg.ManifestRevision);
        writer.WriteString("modelIdentity", cfg.ModelIdentity);
        writer.WriteString("embeddingRevision", cfg.EmbeddingRevision);
        writer.WriteString("recipeHash", cfg.RecipeHashHex);
        writer.WriteNumber("dimensions", cfg.Dimensions);
        writer.WriteString("distanceFunction", cfg.DistanceFunction);
        writer.WriteString("queryPrefix", cfg.QueryPrefix);
        writer.WriteString("documentPrefix", cfg.DocumentPrefix);
        writer.WriteString("chunkerId", cfg.ChunkerId);
        writer.WriteBoolean("fullTextIndexed", cfg.FullTextIndexed);
        writer.WriteNumber("fullTextRemoveDiacritics", cfg.FullTextRemoveDiacritics);
        writer.WriteString("searchMode", cfg.SearchMode);
        writer.WriteNumber("topK", cfg.TopK);
        writer.WriteNumber("candidateDepth", cfg.CandidateDepth);
        writer.WriteString("weights", cfg.WeightsDescriptor);
        writer.WriteNumber("indexBytes", cfg.IndexBytes);
        writer.WriteNumber("indexedChunks", cfg.IndexedChunks);
        writer.WriteNumber("embeddedTokens", cfg.EmbeddedTokens);
        writer.WriteNumber("coldQueryLatencyMs", Round4(cfg.ColdQueryLatencyMs));
        writer.WriteNumber("warmMeanQueryLatencyMs", Round4(cfg.WarmMeanQueryLatencyMs));
        writer.WriteNumber("warmP50QueryLatencyMs", Round4(cfg.WarmP50QueryLatencyMs));
        writer.WriteNumber("warmP95QueryLatencyMs", Round4(cfg.WarmP95QueryLatencyMs));
        writer.WriteNumber("managedAllocatedBytes", cfg.ManagedAllocatedBytes);
        writer.WriteNumber("totalCommittedHeapBytes", cfg.TotalCommittedHeapBytes);

        if (cfg.Summary is { } summary)
        {
            writer.WriteBoolean("allIsolationsPassed", summary.AllIsolationsPassed);
            writer.WriteNumber("totalScopeViolations", summary.TotalScopeViolations);

            writer.WritePropertyName("aggregates");
            writer.WriteStartObject();
            WriteAggregate(writer, "overall", summary.Overall);
            WriteAggregate(writer, "dev", summary.Dev);
            WriteAggregate(writer, "heldOut", summary.HeldOut);
            writer.WriteEndObject();

            writer.WritePropertyName("noAnswer");
            writer.WriteStartObject();
            writer.WriteNumber("queryCount", summary.NoAnswer.NoAnswerQueryCount);
            writer.WriteNumber("emptyResultQueryCount", summary.NoAnswer.EmptyResultQueryCount);
            writer.WriteString("declaredPolicy", summary.NoAnswer.DeclaredPolicyName);
            if (summary.NoAnswer.Threshold is { } threshold)
            {
                writer.WriteNumber("threshold", threshold);
            }
            else
            {
                writer.WriteNull("threshold");
            }

            if (summary.NoAnswer.AbstainedCount is { } abstained)
            {
                writer.WriteNumber("abstainedCount", abstained);
            }
            else
            {
                writer.WriteNull("abstainedCount");
            }

            if (summary.NoAnswer.FalseAnswerCount is { } falseAns)
            {
                writer.WriteNumber("falseAnswerCount", falseAns);
            }
            else
            {
                writer.WriteNull("falseAnswerCount");
            }

            writer.WriteEndObject();

            writer.WriteStartArray("queries");
            foreach (var q in summary.Queries)
            {
                writer.WriteStartObject();
                writer.WriteString("queryId", q.QueryId);
                writer.WriteString("queryClass", q.QueryClass);
                writer.WriteString("split", q.Split);
                writer.WriteBoolean("answerable", q.Answerable);
                writer.WriteBoolean("isolationPassed", q.IsolationPassed);
                writer.WriteNumber("scopeViolations", q.ScopeViolations);
                writer.WriteNumber("passageRecallAtK", Round4(q.Passage.RecallAtK));
                writer.WriteNumber("passageMrr", Round4(q.Passage.ReciprocalRank));
                writer.WriteNumber("passageNdcgAtK", Round4(q.Passage.NdcgAtK));
                writer.WriteNumber("documentRecallAtK", Round4(q.Document.RecallAtK));
                writer.WriteNumber("documentMrr", Round4(q.Document.ReciprocalRank));
                writer.WriteNumber("documentNdcgAtK", Round4(q.Document.NdcgAtK));

                writer.WriteStartArray("hits");
                foreach (var h in q.Hits)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("rank", h.Rank);
                    writer.WriteString("sourceId", h.SourceId);
                    writer.WriteString("documentId", h.DocumentId);
                    writer.WriteNumber("ordinal", h.Ordinal);
                    writer.WriteNumber("score", Round6(h.Score));
                    writer.WriteBoolean("inScope", h.InScope);
                    writer.WriteString("matchedAnchorId", h.MatchedAnchorId);
                    writer.WriteNumber("grade", h.CreditedGrade);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteAggregate(Utf8JsonWriter writer, string propertyName, AnswerableAggregateMetrics agg)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartObject();
        writer.WriteNumber("k", agg.K);
        writer.WriteString("averagingRule", agg.AveragingRule);
        writer.WriteNumber("answerableQueryCount", agg.AnswerableQueryCount);
        writer.WriteNumber("passageRecallAtK", Round4(agg.PassageRecallAtK));
        writer.WriteNumber("passageMrr", Round4(agg.PassageMrr));
        writer.WriteNumber("passageNdcgAtK", Round4(agg.PassageNdcgAtK));
        writer.WriteNumber("documentRecallAtK", Round4(agg.DocumentRecallAtK));
        writer.WriteNumber("documentMrr", Round4(agg.DocumentMrr));
        writer.WriteNumber("documentNdcgAtK", Round4(agg.DocumentNdcgAtK));
        writer.WriteEndObject();
    }

    private static void WriteComparison(Utf8JsonWriter writer, PairedRunComparison cmp)
    {
        writer.WriteStartObject();
        writer.WriteString("baselineConfigId", cmp.BaselineConfigId);
        writer.WriteString("candidateConfigId", cmp.CandidateConfigId);
        writer.WriteString("split", cmp.SplitFilter);
        writer.WriteNumber("k", cmp.K);
        writer.WriteNumber("comparedAnswerableQueries", cmp.ComparedAnswerableQueries);
        writer.WriteNumber("passageWins", cmp.PassageWins);
        writer.WriteNumber("passageLosses", cmp.PassageLosses);
        writer.WriteNumber("passageTies", cmp.PassageTies);
        writer.WriteNumber("passageRecallDelta", Round4(cmp.PassageRecallDelta));
        writer.WriteNumber("passageMrrDelta", Round4(cmp.PassageMrrDelta));
        writer.WriteNumber("passageNdcgDelta", Round4(cmp.PassageNdcgDelta));
        writer.WriteNumber("documentRecallDelta", Round4(cmp.DocumentRecallDelta));
        writer.WriteNumber("documentMrrDelta", Round4(cmp.DocumentMrrDelta));
        writer.WriteNumber("documentNdcgDelta", Round4(cmp.DocumentNdcgDelta));

        writer.WriteStartArray("largestRegressionsByClass");
        foreach (var reg in cmp.LargestRegressionsByClass)
        {
            writer.WriteStartObject();
            writer.WriteString("queryClass", reg.QueryClass);
            writer.WriteString("queryId", reg.QueryId);
            writer.WriteString("split", reg.Split);
            writer.WriteNumber("baselinePassageNdcg", Round4(reg.BaselinePassageNdcg));
            writer.WriteNumber("candidatePassageNdcg", Round4(reg.CandidatePassageNdcg));
            writer.WriteNumber("passageNdcgDelta", Round4(reg.PassageNdcgDelta));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static double Round4(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    private static double Round6(double value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);

    private sealed class EvalPaths(string root) : IEdgePaths
    {
        public string Data => root;

        public string Cache => Path.Combine(root, "cache");
    }

    private sealed class EvalModelPaths(string root) : IEdgeModelPaths
    {
        public string Models => Ensure("models");

        public string OrtCache => Ensure("ort-cache");

        private string Ensure(string leaf)
        {
            var directory = Path.Combine(root, leaf);
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
