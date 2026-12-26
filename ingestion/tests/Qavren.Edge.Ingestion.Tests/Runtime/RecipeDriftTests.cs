using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Qavren.Edge.Sqlite;
using Qavren.Edge.VectorData;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Runtime;

/// <summary>
/// Error 6009, both branches. Which branch a consumer is on is not a detail: a run that throws and
/// a run that silently re-embeds a whole corpus are the two most different outcomes this package
/// has, and both are reachable from one boolean.
/// </summary>
public sealed class RecipeDriftTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class VersionedExtractor(int version, bool fail) : IDocumentExtractor
    {
        public string Id => "revision";
        public int Version => version;
        public IReadOnlyList<string> Extensions => [".rev"];
        public IReadOnlyList<string> MediaTypes => ["text/revision"];
        public bool CanExtract(DocumentSourceItem item) => true;
        public ValueTask<ExtractedDocument> ExtractAsync(
            DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken) =>
            fail && item.DocumentId == "b.rev"
                ? throw new IOException("Injected extraction failure")
                : new PlainTextExtractor().ExtractAsync(item, context, cancellationToken);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Failed_refresh_keeps_the_successful_identity_and_retries(bool timestamp, bool changeContent)
    {
        using var first = await IngestionTestHost.StartAsync(o => o.Extractors.Add(new VersionedExtractor(1, false)));
        var root = first.Services.GetRequiredService<IEdgePaths>().Data;
        var source = new RecordingSource().Add("a.rev", "alpha", "text/revision").Add("b.rev", "bravo", "text/revision");
        await first.Pipeline.RunAsync(source, cancellationToken: Token);
        var original = await first.State().GetDocumentAsync("chunks", "memory", "b.rev", Token);
        Assert.NotNull(original);
        if (changeContent)
        {
            source.Replace("b.rev", "delta");
        }

        Task<IngestionTestHost> Open(bool fail) => IngestionTestHost.StartAsync(o =>
        {
            o.SkipUnchangedByTimestamp = timestamp;
            o.Extractors.Add(new VersionedExtractor(changeContent ? 1 : 2, fail));
        }, root: root);

        using var broken = await Open(true);
        var result = await broken.Pipeline.RunAsync(source, options: new IngestionRunOptions { Force = true }, cancellationToken: Token);
        Assert.Equal(IngestionRunOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.DocumentsFailed);
        var retained = await broken.State().GetDocumentAsync("chunks", "memory", "b.rev", Token);
        Assert.NotNull(retained);
        Assert.Equal(1, retained.ChunkCount);
        var status = await broken.Pipeline.GetStatusAsync(ct: Token);
        using var repaired = await Open(false);
        var retry = await repaired.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(1, retry.DocumentsIndexed);
        Assert.Equal(1, retry.DocumentsSkipped);
        Assert.Equal(1, retry.EmbedCalls);
        Assert.Equal(original.RecipeHash, retained.RecipeHash);
        Assert.Equal(original.ContentHash, retained.ContentHash);
        Assert.Equal(1, status.RecipeStaleCount);
        Assert.Equal(0, (await repaired.Pipeline.GetStatusAsync(ct: Token)).FailedCount);
        Assert.Equal(0, (await repaired.Pipeline.RunAsync(source, cancellationToken: Token)).EmbedCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_different_query_generator_is_rejected_before_embedding(bool hybrid)
    {
        using var first = await IngestionTestHost.StartAsync();
        await first.Pipeline.RunAsync(new RecordingSource().Add("a.txt", "alpha"), cancellationToken: Token);
        var query = new RecordingEmbeddingGenerator(distinctPerText: true);
        using var other = await IngestionTestHost.StartAsync(
            configureStore: o => o.QueryEmbeddingGenerator = query, root: first.Services.GetRequiredService<IEdgePaths>().Data);
        var collection = other.Services.GetRequiredService<EdgeVectorStore>().GetDynamicCollection(
            "chunks", IngestionSchema.BuildDefinition(384, DistanceFunction.CosineDistance, true));
        var results = hybrid
            ? collection.HybridSearchAsync("alpha", ["alpha"], 1,
                new HybridSearchOptions<Dictionary<string, object?>> { AdditionalProperty = r => r[IngestionColumns.Text] }, Token)
            : collection.SearchAsync("alpha", 1, cancellationToken: Token);
        var error = await Assert.ThrowsAsync<EdgeIngestionException>(async () =>
        {
            await foreach (var hit in results.ConfigureAwait(true))
            {
                _ = hit;
            }
        });
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, error.Code);
        Assert.Equal(0, query.CallCount);
    }

    [Fact]
    public async Task Same_width_model_change_is_refused_before_any_document_or_run_write()
    {
        using var initial = await IngestionTestHost.StartAsync(o => o.Extractors.Add(new VersionedExtractor(1, false)));
        var source = new RecordingSource().Add("a.rev", "alpha", "text/revision").Add("b.rev", "bravo", "text/revision");
        var root = initial.Services.GetRequiredService<IEdgePaths>().Data;
        var before = await initial.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(2, before.DocumentsIndexed);
        source.ResetOpens();
        using var b = await IngestionTestHost.StartAsync(o =>
        {
            o.Model = ChunkModelProfile.MiniLmL6V2Fp32;
            o.Extractors.Add(new VersionedExtractor(1, true));
        }, configureGenerator: new RecordingEmbeddingGenerator(distinctPerText: true), root: root);
        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            b.Pipeline.RunAsync(source, options: new IngestionRunOptions { Force = true }, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, error.Code);
        Assert.Empty(source.Opens);
        Assert.Equal(0, b.Generator.CallCount);
        Assert.Equal(before.RunId, (await initial.Pipeline.GetStatusAsync(ct: Token)).LastRunId);
    }

    private static Task<IngestionTestHost> OpenAsync(string revision, string? root = null)
    {
        var generator = new RecordingEmbeddingGenerator(distinctPerText: revision == "B");
        return IngestionTestHost.StartAsync(o => o.Model = o.Model with { EmbeddingRevision = revision },
            o => o.QueryEmbeddingGenerator = generator, configureGenerator: generator, root: root);
    }

    private static async Task<string> HitAsync(IngestionTestHost host, string collection = "chunks")
    {
        var chunks = host.Services.GetRequiredService<EdgeVectorStore>().GetDynamicCollection(
            collection, IngestionSchema.BuildDefinition(384, DistanceFunction.CosineDistance, true));
        var hit = await chunks.SearchAsync("alpha", 1, cancellationToken: Token).SingleAsync(Token).ConfigureAwait(true);
        return IngestedChunk.FromRecord(hit.Record).DocumentId;
    }

    [Fact]
    public async Task Same_profile_new_revision_cannot_query_or_reuse_the_original_space()
    {
        using var original = await OpenAsync("A");
        var source = new RecordingSource().Add("a.txt", "alpha");
        await original.Pipeline.RunAsync(source, cancellationToken: Token);
        var root = original.Services.GetRequiredService<IEdgePaths>().Data;
        using var next = await OpenAsync("B", root);
        await Assert.ThrowsAsync<EdgeIngestionException>(() => HitAsync(next));
        await Assert.ThrowsAsync<EdgeIngestionException>(() => next.Pipeline.RunAsync(
            new RecordingSource("other").Add("duplicate.txt", "alpha"), cancellationToken: Token));
        Assert.Equal(0, next.Generator.CallCount);
        Assert.Equal("a.txt", await HitAsync(original));
        var a = await original.Pipeline.GetRecipeAsync(Token);
        var b = await next.Pipeline.GetRecipeAsync(Token);
        Assert.NotEqual(a.EmbeddingIdentity, b.EmbeddingIdentity);
        Assert.NotEqual(a.Hash, b.Hash);
        Assert.Equal("04295839e0b2a8eb7821ae1d48a21e9bb4f85a6d07c14d9405190fa9d70f5588", a.EmbeddingIdentity);
    }

    [Fact]
    public async Task Failed_extraction_after_a_partial_window_does_not_certify_an_unfinished_document()
    {
        using var original = await IngestionTestHost.StartAsync(o => o.Extractors.Add(new VersionedExtractor(1, false)));
        var source = new RecordingSource().Add("b.rev", Integration.Prose.Document(40, 150), "text/revision");
        var partial = await original.Pipeline.RunAsync(source, options: new IngestionRunOptions
        {
            Budget = new IngestionBudget { MaxChunks = 32 },
        }, cancellationToken: Token);
        Assert.Equal(IngestionRunOutcome.Suspended, partial.Outcome);
        var root = original.Services.GetRequiredService<IEdgePaths>().Data;
        using var broken = await IngestionTestHost.StartAsync(o => o.Extractors.Add(new VersionedExtractor(1, true)), root: root);
        var failed = await broken.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(1, failed.DocumentsFailed);
        var resumed = await original.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(1, resumed.DocumentsIndexed);
        Assert.Equal(8, resumed.ChunksAdded);
        Assert.Equal(32, resumed.ChunksUnchanged);
    }

    [Fact]
    public async Task Two_hosts_cannot_claim_different_spaces_for_the_first_window()
    {
        using var a = await OpenAsync("A");
        using var b = await OpenAsync("B", a.Services.GetRequiredService<IEdgePaths>().Data);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> TryClaimAsync(IngestionTestHost host)
        {
            await ready.Task.ConfigureAwait(false);
            try
            {
                var run = await host.Pipeline.RunAsync(new RecordingSource().Add("a.txt", "alpha"),
                    cancellationToken: Token).ConfigureAwait(false);
                Assert.Equal(1, run.DocumentsIndexed);
                return true;
            }
            catch (EdgeIngestionException ex) when (ex.Code == EdgeErrorCode.IngestionRecipeChanged)
            {
                return false;
            }
        }

        var writers = new[] { TryClaimAsync(a), TryClaimAsync(b) };
        ready.SetResult();
        var claims = await Task.WhenAll(writers);
        Assert.NotEqual(claims[0], claims[1]);
        Assert.Equal(1, a.Generator.CallCount + b.Generator.CallCount);
        Assert.Equal("a.txt", await HitAsync(claims[0] ? a : b));
        await Assert.ThrowsAsync<EdgeIngestionException>(() => HitAsync(claims[0] ? b : a));
    }

    [Fact]
    public async Task A_legacy_collection_cannot_be_claimed_by_guessing_its_width()
    {
        using var host = await OpenAsync("A");
        var source = new RecordingSource().Add("a.txt", "alpha");
        var before = await host.Pipeline.RunAsync(source, cancellationToken: Token);
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(true))
        {
            await connection.ExecuteAsync("""DELETE FROM "qedge_ingest_meta" WHERE "key" LIKE 'active_embedding:%'""",
                parameters: null, Token);
        }

        using var reopened = await OpenAsync("A", host.Services.GetRequiredService<IEdgePaths>().Data);
        await Assert.ThrowsAsync<EdgeIngestionException>(() => HitAsync(reopened));
        await Assert.ThrowsAsync<EdgeIngestionException>(() => reopened.Pipeline.RunAsync(source, cancellationToken: Token));
        var status = await reopened.Pipeline.GetStatusAsync(ct: Token);
        Assert.Equal(before.RunId, status.LastRunId);
        Assert.Equal(1, status.ChunkCount);
        Assert.Equal(0, reopened.Generator.CallCount);
    }

    [Fact]
    public async Task Missing_external_revision_refuses_a_run_before_opening_the_source()
    {
        using var host = await OpenAsync(" ");
        var source = new RecordingSource().Add("a.txt", "alpha");
        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() =>
            host.Pipeline.RunAsync(source, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, error.Code);
        Assert.Empty(source.Opens);
        Assert.Null((await host.Pipeline.GetStatusAsync(ct: Token)).LastRunId);
    }

    [Fact]
    public async Task Separate_collection_rebuild_keeps_the_old_collection_readable()
    {
        var a = new RecordingEmbeddingGenerator();
        var b = new RecordingEmbeddingGenerator(distinctPerText: true);
        using var host = await IngestionTestHost.StartAsync(
            o => o.Model = o.Model with { EmbeddingRevision = "A" },
            o => o.QueryEmbeddingGenerator = a,
            configure: edge =>
            {
                edge.Services.AddKeyedSingleton<Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>>("v2", b);
                edge.AddVectorStore("v2", o => o.QueryEmbeddingGenerator = b);
                edge.AddIngestion(3, o =>
                {
                    o.CollectionName = "chunks_v2";
                    o.StoreName = "v2";
                    o.Model = o.Model with { EmbeddingRevision = "B" };
                });
            }, configureGenerator: a);
        var source = new RecordingSource().Add("a.txt", "alpha");
        await host.Pipeline.RunAsync(source, "chunks", cancellationToken: Token);
        await host.Pipeline.RunAsync(source, "chunks_v2", cancellationToken: Token);
        Assert.Equal(1, b.CallCount);
        Assert.Equal("a.txt", await HitAsync(host));
        await Assert.ThrowsAsync<EdgeIngestionException>(() => HitAsync(host, "chunks_v2"));
        var store = host.Services.GetRequiredKeyedService<VectorStore>("v2");
        var rebuilt = store.GetDynamicCollection("chunks_v2", IngestionSchema.BuildDefinition(384, DistanceFunction.CosineDistance, true));
        var hit = await rebuilt.SearchAsync("alpha", 1, cancellationToken: Token).SingleAsync(Token).ConfigureAwait(true);
        Assert.Equal("a.txt", IngestedChunk.FromRecord(hit.Record).DocumentId);
    }

    [Fact]
    public async Task The_recipe_hash_is_thirty_two_lowercase_hex_and_is_reported_on_every_run()
    {
        using var host = await IngestionTestHost.StartAsync();
        var recipe = await host.Pipeline.GetRecipeAsync(Token);

        Assert.Equal(32, recipe.Hash.Length);
        Assert.Equal(recipe.Hash, recipe.Hash.ToLowerInvariant());

        var result = await host.Pipeline.RunAsync(
            new RecordingSource().Add("a.txt", "alpha"), cancellationToken: Token);
        Assert.Equal(recipe.Hash, result.RecipeHash);
    }

    [Fact]
    public async Task StrictRecipe_throws_6009_on_the_first_drifted_document_before_any_embed_or_write()
    {
        using var host = await IngestionTestHost.StartAsync(o => o.StrictRecipe = true);
        var source = new RecordingSource().Add("a.txt", "alpha").Add("b.txt", "beta");

        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        var stored = await ForceRecipeDriftAsync(host);
        var runBefore = (await host.Pipeline.GetStatusAsync(ct: Token)).LastRunId;

        var callsBefore = host.Generator.CallCount;
        var chunksBefore = (await host.Pipeline.GetStatusAsync(ct: Token)).ChunkCount;

        var error = await Assert.ThrowsAsync<EdgeIngestionException>(
            () => host.Pipeline.RunAsync(source, cancellationToken: Token));

        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, error.Code);
        Assert.Contains(stored, error.Message, StringComparison.Ordinal);

        // BOTH hashes, 32 hex each. The current one is the DOCUMENT's recipe - the baseline with
        // the selected extractor's fingerprint substituted (spec 9.2) - not the baseline itself, so
        // the assertion is on shape and difference rather than on GetRecipeAsync's value.
        var hashes = System.Text.RegularExpressions.Regex
            .Matches(error.Message, "[0-9a-f]{32}")
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(2, hashes.Count);
        Assert.Contains(stored, hashes);

        // No embed and no write happened.
        Assert.Equal(runBefore, (await host.Pipeline.GetStatusAsync(ct: Token)).LastRunId);
        Assert.Equal(callsBefore, host.Generator.CallCount);
        Assert.Equal(chunksBefore, (await host.Pipeline.GetStatusAsync(ct: Token)).ChunkCount);
    }

    [Fact]
    public async Task The_default_re_indexes_every_drifted_document_and_logs_915_exactly_once()
    {
        using var host = await IngestionTestHost.StartAsync();
        var source = new RecordingSource().Add("a.txt", "alpha").Add("b.txt", "beta");

        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        var stored = await ForceRecipeDriftAsync(host);

        var result = await host.Pipeline.RunAsync(source, cancellationToken: Token);

        Assert.Equal(IngestionRunOutcome.Completed, result.Outcome);
        Assert.Equal(2, result.DocumentsIndexed);

        var drift = host.Logs.Lines.Where(l => l.StartsWith("915|", StringComparison.Ordinal)).ToList();
        Assert.Single(drift);
        Assert.Contains(stored, drift[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_recipe_drift_leaves_the_stale_chunks_replaced_rather_than_duplicated()
    {
        using var host = await IngestionTestHost.StartAsync();
        var source = new RecordingSource().Add("a.txt", "alpha");

        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        await ForceRecipeDriftAsync(host);
        await host.Pipeline.RunAsync(source, cancellationToken: Token);

        var status = await host.Pipeline.GetStatusAsync(ct: Token);
        Assert.Equal(1, status.ChunkCount);
    }

    /// <summary>
    /// Spec 9.2: "Because the extractor fingerprint is per-document rather than per-registry,
    /// bumping <c>PdfTextExtractor.Version</c> dirties PDFs and leaves a Markdown corpus alone."
    /// Registering a second extractor for a format nothing in the corpus uses must therefore
    /// re-index nothing — which is exactly what hashing <c>Registry.Describe()</c> got wrong.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task Registering_or_bumping_an_extractor_for_another_format_re_indexes_nothing(int widgetVersion)
    {
        var root = Path.Combine(Path.GetTempPath(), "qedge-ingestion-tests", Guid.NewGuid().ToString("N"));
        var source = new RecordingSource().Add("a.txt", "alpha").Add("b.txt", "beta");

        try
        {
            using (var first = await IngestionTestHost.StartAsync(root: root))
            {
                var run = await first.Pipeline.RunAsync(source, cancellationToken: Token);
                Assert.Equal(2, run.DocumentsIndexed);
            }

            // Same corpus, same everything, plus one extractor claiming a format the corpus does not
            // contain. If the recipe hashed the registry's SET, both text documents would be dirty
            // and both would be re-embedded - which is the whole reason spec 9.2 pins the
            // fingerprint to the SELECTED extractor.
            using var second = await IngestionTestHost.StartAsync(
                configure: edge => edge.AddDocumentExtractor(new WidgetExtractor(version: widgetVersion)),
                root: root);

            var result = await second.Pipeline.RunAsync(source, cancellationToken: Token);

            Assert.Equal(IngestionRunOutcome.Completed, result.Outcome);
            Assert.Equal(2, result.DocumentsSkipped);
            Assert.Equal(0, result.DocumentsIndexed);
            Assert.Equal(0, result.EmbedCalls);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// The composition itself: one fingerprint in, one hash out, and a bump to a fingerprint nothing
    /// selected leaves the selected one's hash alone.
    /// </summary>
    [Fact]
    public async Task The_fingerprint_is_the_only_extractor_input_to_the_hash()
    {
        using var host = await IngestionTestHost.StartAsync();
        var baseline = await host.Pipeline.GetRecipeAsync(Token);

        var text = Internal.RecipeComposition.WithExtractor(baseline, "text:1");
        var pdf = Internal.RecipeComposition.WithExtractor(baseline, "pdf:1");
        var pdfBumped = Internal.RecipeComposition.WithExtractor(baseline, "pdf:2");

        Assert.Equal(text.Hash, Internal.RecipeComposition.WithExtractor(baseline, "text:1").Hash);
        Assert.NotEqual(text.Hash, pdf.Hash);
        Assert.NotEqual(pdf.Hash, pdfBumped.Hash);

        // The baseline stands in for "no extractor selected yet" and is not any real fingerprint.
        Assert.NotEqual(baseline.Hash, text.Hash);
        Assert.Equal("*", baseline.ExtractorFingerprint);
    }

    /// <summary>
    /// Rewrites every stored <c>recipe_hash</c> to a value this build never produces. That is what
    /// a consumer changing <c>MaxTokens</c> does, without needing a second host.
    /// </summary>
    private static async Task<string> ForceRecipeDriftAsync(IngestionTestHost host)
    {
        var drifted = ContentHash.OfText("a recipe this build never produces");
        var connection = await host.Database.OpenConnectionAsync(Token).ConfigureAwait(true);
        await using (connection.ConfigureAwait(true))
        {
            await connection.ExecuteAsync(
                """UPDATE "qedge_ingest_document" SET "recipe_hash" = $h""",
                [new SqliteParameter("$h", drifted.ToBlob())],
                Token).ConfigureAwait(true);
        }

        return drifted.ToHex();
    }
}
