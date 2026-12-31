using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Onnx;
using Qavren.Edge.Onnx;
using Qavren.Edge.Sqlite;
using Qavren.Edge.VectorData;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Runtime;

public sealed class IndexMigrationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IngestionSource Source(string id = "one", string text = "orchid amber") =>
        IngestionSource.Single(id, "text/plain", _ => ValueTask.FromResult<Stream>(
            new MemoryStream(Encoding.UTF8.GetBytes(text))), "files");

    private static Task<IngestionTestHost> StartAsync(string? root = null, bool available = true, int width = 384,
        Action<IngestionOptions>? configure = null, bool distinct = false)
    {
        var generator = new RecordingEmbeddingGenerator(distinctPerText: distinct);
        return IngestionTestHost.StartAsync(configureIngestion: configure, configureGenerator: generator,
            configureStore: o => o.EmbeddingGenerator = generator, configure: edge =>
        {
            edge.AddIndexMigrations(3);
            edge.Services.AddKeyedSingleton("b", new IndexProfile(
                ChunkModelProfile.MiniLmL6V2Int8 with { EmbeddingRevision = "target", Dimensions = width },
                new FakeChunkTokenizer(), new RecordingEmbeddingGenerator(width, distinctPerText: distinct), _ => ValueTask.FromResult(available)));
        }, root: root);
    }

    private static IndexRebuild Request(IngestionSource source) =>
        new("b", [source], [new IndexProbe("orchid", "files", "one")]);

    [Fact]
    public async Task Preflight_refuses_missing_input_and_insufficient_space_before_staging()
    {
        using var host = await StartAsync();
        var index = host.Services.GetRequiredService<IngestionIndex>();
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            index.PlanAsync(Request(Source("different")), cancellationToken: Token));
        var request = Request(Source()) with { ReserveBytes = long.MaxValue };
        var plan = await index.PlanAsync(request, cancellationToken: Token);
        Assert.False(plan.Ready);
        Assert.Equal(1, plan.DocumentCount);
        Assert.True(plan.VectorBytes > 0 && plan.TextBytes > 0 && plan.WalBytes > 0 && plan.IndexBytes > 0);
        await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            index.RebuildAsync(request, cancellationToken: Token));
        using var db = await host.Database.OpenConnectionAsync(Token);
        Assert.Equal(3, await db.ScalarAsync<int>("PRAGMA user_version", cancellationToken: Token));
        Assert.Equal(1, await db.ScalarAsync<int>("SELECT count(*) FROM qedge_ingest_generation", cancellationToken: Token));
    }

    private static async Task<string> HitAsync(IndexSnapshot snapshot, bool hybrid = false)
    {
        var results = hybrid
            ? snapshot.Collection.HybridSearchAsync("orchid", ["orchid"], 1,
                new() { AdditionalProperty = row => row[IngestionColumns.Text] }, Token)
            : snapshot.Collection.SearchAsync("orchid", 1, cancellationToken: Token);
        await foreach (var hit in results.ConfigureAwait(true))
        {
            return IngestedChunk.FromRecord(hit.Record).Text;
        }

        return string.Empty;
    }

    [Theory]
    [InlineData(384)]
    [InlineData(256)]
    public async Task Reader_keeps_its_generation_across_cutover_and_rollback(int width)
    {
        using var host = await StartAsync(width: width);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        IndexGeneration published;
        using (var first = await index.OpenAsync(cancellationToken: Token))
        {
            Assert.Equal("original", first.Generation.Id);
            Assert.Equal("orchid amber", await HitAsync(first));
            published = await index.RebuildAsync(Request(Source(text: "orchid blue")), cancellationToken: Token);
            using var second = await index.OpenAsync(cancellationToken: Token);
            Assert.Equal(published.Id, second.Generation.Id);
            Assert.Equal("orchid blue", await HitAsync(second, hybrid: true));
            Assert.Equal("orchid amber", await HitAsync(first, hybrid: true));
            Assert.Equal(width, (await host.Pipeline.GetRecipeAsync(Token)).Dimensions);
            await index.RollbackAsync(published.Id, cancellationToken: Token);
            Assert.Equal("orchid blue", await HitAsync(second));
            await Assert.ThrowsAsync<EdgeIngestionException>(() =>
                index.DiscardAsync(published.Id, cancellationToken: Token));
        }

        await index.DiscardAsync(published.Id, cancellationToken: Token);
        using var restored = await index.OpenAsync(cancellationToken: Token);
        Assert.Equal("orchid amber", await HitAsync(restored));
        Assert.Single(await index.ListAsync(cancellationToken: Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_collection_from_an_older_tokenization_is_refused_until_a_cutover_replaces_it(bool unidentified)
    {
        // What an upgrade that only bumps the embedding revision looks like from an existing
        // database: a pre-release collection carries the old identity, a 1.0.x one carries none.
        using var old = await StartAsync(configure: o => o.Model = o.Model with { EmbeddingRevision = "before" });
        await old.Pipeline.RunAsync(Source(), cancellationToken: Token);
        if (unidentified)
        {
            using var db = await old.Database.OpenConnectionAsync(Token);
            Assert.Equal(1, await db.ExecuteAsync(
                "DELETE FROM qedge_ingest_meta WHERE key='active_embedding:chunks'", cancellationToken: Token));
        }

        using var next = await StartAsync(old.Services.GetRequiredService<IEdgePaths>().Data);
        var index = next.Services.GetRequiredService<IngestionIndex>();
        var search = await Assert.ThrowsAsync<EdgeIngestionException>(() => index.OpenAsync(cancellationToken: Token));
        var run = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            next.Pipeline.RunAsync(Source(), cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, search.Code);
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, run.Code);

        var published = await index.RebuildAsync(Request(Source()), cancellationToken: Token);
        using (var fresh = await index.OpenAsync(cancellationToken: Token))
        {
            Assert.Equal(published.Id, fresh.Generation.Id);
            Assert.Equal("orchid amber", await HitAsync(fresh));
        }

        // The old vectors have no matching encoder in this build, so there is nothing to roll back to.
        var rollback = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            index.RollbackAsync(published.Id, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, rollback.Code);
    }

    /// <summary>
    /// A database written with the <c>wordpiece:</c> tokenizer and the MiniLM revision that
    /// <c>AddOnnxIngestion</c> derived as <c>onnx-v1</c>, opened by the current bridge. Previews
    /// stored that identity; 1.0.x stored none.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_current_onnx_bridge_refuses_a_collection_of_the_old_tokenization(bool released)
    {
        using var old = await IngestionTestHost.StartAsync(
            o => o.Model = ChunkModelProfile.MiniLmL6V2Int8 with
            {
                EmbeddingRevision = "a5639977600dcc0b09452b05c5b98333273db75394612b7be18594eff7081aea",
            },
            configure: edge => edge.AddIndexMigrations(3).Services
                .AddSingleton<IChunkTokenizer>(new FakeChunkTokenizer(id: "wordpiece:256:uncased")));
        await old.Pipeline.RunAsync(Source(), cancellationToken: Token);
        if (released)
        {
            using var db = await old.Database.OpenConnectionAsync(Token);
            Assert.Equal(1, await db.ExecuteAsync(
                "DELETE FROM qedge_ingest_meta WHERE key='active_embedding:chunks'", cancellationToken: Token));
        }

        using var generator = new Integration.PresetPublishingGenerator(EmbeddingPresets.MiniLmL6V2Int8);
        using var next = IngestionTestHost.Build(
            edge =>
            {
                edge.AddOnnx();
                edge.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(generator);
                edge.Services.AddSingleton<IEmbeddingGenerator>(generator);
                edge.AddVectorStore().AddIngestion(1).AddOnnxIngestion().AddIndexMigrations(3);
            },
            root: old.Services.GetRequiredService<IEdgePaths>().Data);
        await next.GetRequiredService<IEdgeHost>().EnsureStartedAsync(Token);

        var search = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            next.GetRequiredService<IngestionIndex>().OpenAsync(cancellationToken: Token));
        var run = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            next.GetRequiredService<IIngestionPipeline>().RunAsync(Source(), cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, search.Code);
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, run.Code);
        Assert.Equal(0, generator.Inner.CallCount);
    }

    [Fact]
    public async Task Writes_follow_publication_and_disable_rollback()
    {
        using var host = await StartAsync();
        var index = host.Services.GetRequiredService<IngestionIndex>();
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        var published = await index.RebuildAsync(Request(Source(text: "orchid blue")), cancellationToken: Token);
        var result = await host.Pipeline.RunAsync(Source(text: "orchid green"), cancellationToken: Token);
        Assert.Equal("chunks", result.CollectionName);
        Assert.Equal(1, result.DocumentsIndexed);
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RollbackAsync(published.Id, cancellationToken: Token));
        using var current = await index.OpenAsync(cancellationToken: Token);
        Assert.Equal("orchid green", await HitAsync(current));
        await host.Pipeline.RemoveDocumentAsync("files", "one", ct: Token);
        Assert.Equal(0, (await host.Pipeline.GetStatusAsync(ct: Token)).DocumentCount);
    }

    private sealed class Checkpoint(Action<IndexGeneration> callback) : IProgress<IndexGeneration>
    {
        public void Report(IndexGeneration value) => callback(value);
    }

    [Theory]
    [InlineData("Building", 0)]
    [InlineData("Building", 1)]
    [InlineData("Building", 2)]
    [InlineData("Validating", 2)]
    public async Task Restart_resumes_only_the_committed_snapshot(string state, int count)
    {
        using var first = await StartAsync();
        var root = first.Services.GetRequiredService<IEdgePaths>().Data;
        await first.Pipeline.RunAsync(Source(), cancellationToken: Token);
        var request = Request(Source(text: "orchid blue")) with
        {
            Sources = [Source(text: "orchid blue"), new RecordingSource("more").Add("two", "violet")],
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var index = first.Services.GetRequiredService<IngestionIndex>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.RebuildAsync(request with
        {
            Progress = new Checkpoint(value =>
            {
                if (value.State == state && value.CompletedSources == count)
                {
                    stop.Cancel();
                }
            }),
        }, cancellationToken: stop.Token));
        var pending = Assert.Single(await index.ListAsync(cancellationToken: Token), row => row.State == state);
        Assert.Equal(count, pending.CompletedSources);
        using (var old = await index.OpenAsync(cancellationToken: Token))
        {
            Assert.Equal("original", old.Generation.Id);
            Assert.Equal("orchid amber", await HitAsync(old));
        }

        using var next = await StartAsync(root);
        var retry = next.Services.GetRequiredService<IngestionIndex>();
        var busy = await Assert.ThrowsAsync<EdgeIngestionException>(() => next.Pipeline.RunAsync(Source(), cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionRunAlreadyActive, busy.Code);
        await Assert.ThrowsAsync<EdgeIngestionException>(() => next.Pipeline.RemoveSourceAsync("files", ct: Token));
        await Assert.ThrowsAsync<EdgeIngestionException>(() => next.Pipeline.PruneAsync(Source(), cancellationToken: Token));
        await Assert.ThrowsAsync<EdgeIngestionException>(() => retry.RebuildAsync(Request(Source()), cancellationToken: Token));
        var active = await retry.RebuildAsync(request, cancellationToken: Token);
        Assert.Equal(pending.Id, active.Id);
        Assert.Equal(2, (await next.Pipeline.GetStatusAsync(ct: Token)).IndexedCount);
        using var restarted = await StartAsync(root);
        var restartedIndex = restarted.Services.GetRequiredService<IngestionIndex>();
        using var current = await restartedIndex.OpenAsync(cancellationToken: Token);
        Assert.Equal(active.Id, current.Generation.Id);
        Assert.Equal("orchid blue", await HitAsync(current, hybrid: true));
        using var unavailable = await StartAsync(root, available: false);
        var missing = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            unavailable.Services.GetRequiredService<IngestionIndex>().OpenAsync(cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionEmbeddingGeneratorMissing, missing.Code);
    }

    [Theory]
    [InlineData("INSERT", "Building", 0)]
    [InlineData("UPDATE", "Building", 1)]
    [InlineData("UPDATE", "Building", 2)]
    [InlineData("UPDATE", "Validating", 2)]
    [InlineData("UPDATE", "Retired", 0)]
    [InlineData("UPDATE", "Active", 2)]
    public async Task Aborted_registry_write_reopens_with_only_the_predecessor_visible(string operation, string state, int count)
    {
        using var first = await StartAsync();
        await first.Pipeline.RunAsync(Source(), cancellationToken: Token);
        var index = first.Services.GetRequiredService<IngestionIndex>();
        var request = Request(Source(text: "orchid blue")) with
        {
            Sources = [Source(text: "orchid blue"), new RecordingSource("more").Add("two", "violet")],
        };
        using (var db = await first.Database.OpenConnectionAsync(Token))
        {
            await db.ExecuteAsync($"""
                CREATE TRIGGER reject_checkpoint BEFORE {operation} ON qedge_ingest_generation
                WHEN new.state='{state}' AND new.completed={count}
                BEGIN SELECT RAISE(ABORT,'checkpoint fault'); END;
                """, cancellationToken: Token);
            var error = await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
                index.RebuildAsync(request, cancellationToken: Token));
            Assert.Contains("checkpoint fault", error.Message, StringComparison.Ordinal);
            await db.ExecuteAsync("DROP TRIGGER reject_checkpoint", cancellationToken: Token);
        }

        using var next = await StartAsync(first.Services.GetRequiredService<IEdgePaths>().Data);
        var retry = next.Services.GetRequiredService<IngestionIndex>();
        using var old = await retry.OpenAsync(cancellationToken: Token);
        Assert.Equal("original", old.Generation.Id);
        Assert.Equal("orchid amber", await HitAsync(old));
        var pending = (await retry.ListAsync(cancellationToken: Token)).SingleOrDefault(row => row.State != "Active");
        var published = await retry.RebuildAsync(request, cancellationToken: Token);
        if (operation == "INSERT")
        {
            Assert.Null(pending);
        }
        else
        {
            Assert.Equal(pending?.Id, published.Id);
        }

        using var current = await retry.OpenAsync(cancellationToken: Token);
        Assert.Equal(published.Id, current.Generation.Id);
        Assert.Equal("orchid blue", await HitAsync(current, hybrid: true));
    }

    [Fact]
    public async Task Probe_failure_and_pointer_transaction_failure_leave_original_searchable()
    {
        using var host = await StartAsync();
        var index = host.Services.GetRequiredService<IngestionIndex>();
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        var request = Request(Source(text: "orchid blue"));
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RebuildAsync(request with
        {
            Probes = [new IndexProbe("orchid", "files", "missing")],
        }, cancellationToken: Token));
        var staged = Assert.Single(await index.ListAsync(cancellationToken: Token), row => row.State == "Building");
        using var db = await host.Database.OpenConnectionAsync(Token);
        await db.ExecuteAsync("""
            CREATE TRIGGER reject_pointer BEFORE UPDATE OF state ON qedge_ingest_generation
            WHEN new.state='Active' BEGIN SELECT RAISE(ABORT,'injected'); END;
            """, cancellationToken: Token);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            index.RebuildAsync(request, cancellationToken: Token));
        using (var current = await index.OpenAsync(cancellationToken: Token))
        {
            Assert.Equal("original", current.Generation.Id);
            Assert.Equal("orchid amber", await HitAsync(current));
        }

        await db.ExecuteAsync("DROP TRIGGER reject_pointer", cancellationToken: Token);
        Assert.Equal(staged.Id, (await index.RebuildAsync(request, cancellationToken: Token)).Id);
    }

    private sealed class RetryExtractor : IDocumentExtractor
    {
        public bool Fail { get; set; }
        public string Id => "retry";
        public int Version => 1;
        public IReadOnlyList<string> Extensions => [".rev"];
        public IReadOnlyList<string> MediaTypes => ["text/revision"];
        public bool CanExtract(DocumentSourceItem item) => item.MediaType == "text/revision";
        public ValueTask<ExtractedDocument> ExtractAsync(DocumentSourceItem item, ExtractionContext context,
            CancellationToken cancellationToken) =>
            Fail && item.DocumentId == "b.rev" ? throw new IOException("injected")
                : new PlainTextExtractor().ExtractAsync(item, context, cancellationToken);
    }

    [Fact]
    public async Task Failed_second_document_retries_without_certifying_or_reusing_original_vectors()
    {
        var extractor = new RetryExtractor();
        using var host = await StartAsync(configure: o => o.Extractors.Add(extractor));
        var source = new RecordingSource().Add("a.rev", "orchid", "text/revision").Add("b.rev", "violet", "text/revision");
        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var request = new IndexRebuild("b", [source], [new("orchid", "memory", "a.rev")]);
        extractor.Fail = true;
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RebuildAsync(request, cancellationToken: Token));
        var build = Assert.Single(await index.ListAsync(cancellationToken: Token), x => x.State == "Building");
        Assert.Equal(0, build.CompletedSources);
        Assert.Equal(2, (await host.Pipeline.GetStatusAsync(ct: Token)).IndexedCount);
        var failed = await host.State().GetDocumentAsync(build.PhysicalName, "memory", "b.rev", Token);
        Assert.Equal(IngestionDocumentStatus.Failed, failed?.Status);
        var generator = Assert.IsType<RecordingEmbeddingGenerator>(
            host.Services.GetRequiredKeyedService<IndexProfile>("b").Generator);
        Assert.Single(generator.Calls);
        extractor.Fail = false;
        Assert.Equal(build.Id, (await index.RebuildAsync(request, cancellationToken: Token)).Id);
        Assert.Equal(3, generator.CallCount);
        Assert.Equal(2, (await host.Pipeline.GetStatusAsync(ct: Token)).IndexedCount);
    }

    [Fact]
    public async Task Source_changed_during_validation_requires_explicit_abandonment()
    {
        using var host = await StartAsync();
        var source = new RecordingSource("files").Add("one", "orchid blue");
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RebuildAsync(Request(source) with
        {
            Progress = new Checkpoint(g =>
            {
                if (g.State == "Validating")
                {
                    source.Replace("one", "orchid green");
                }
            }),
        }, cancellationToken: Token));
        var build = Assert.Single(await index.ListAsync(cancellationToken: Token), g => g.State == "Building");
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RebuildAsync(Request(source), cancellationToken: Token));
        await index.DiscardAsync(build.Id, cancellationToken: Token);
        await index.RebuildAsync(Request(source), cancellationToken: Token);
        using var active = await index.OpenAsync(cancellationToken: Token);
        Assert.Equal("orchid green", await HitAsync(active));
    }

    [Fact]
    public async Task More_sources_than_history_limit_and_empty_and_unsupported_items_validate()
    {
        using var host = await StartAsync(configure: o => o.RunHistoryLimit = 1);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var request = Request(Source()) with
        {
            Sources = [Source(), new RecordingSource("extra").Add("empty", "").Add("unknown", "xyz", "unknown/media")],
        };
        await index.RebuildAsync(request, cancellationToken: Token);
        Assert.Equal(3, (await host.Pipeline.GetStatusAsync(ct: Token)).DocumentCount);
        await index.RebuildAsync(new IndexRebuild("b", [], [])
        {
            Removed = [("files", "one"), ("extra", "empty"), ("extra", "unknown")],
        }, cancellationToken: Token);
        Assert.Equal(0, (await host.Pipeline.GetStatusAsync(ct: Token)).DocumentCount);
    }

    [Fact]
    public async Task Stop_during_validation_prevents_publication()
    {
        using var host = await StartAsync();
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var request = Request(Source()) with
        {
            Progress = new Checkpoint(value =>
            {
                if (value.State == "Validating")
                {
                    host.Pipeline.RequestStop("stop");
                }
            }),
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.RebuildAsync(request, cancellationToken: Token));
        Assert.Equal("original", Assert.Single(await index.ListAsync(cancellationToken: Token), g => g.State == "Active").Id);
    }

    [Theory]
    [InlineData(384)]
    [InlineData(256)]
    public async Task Read_in_progress_and_second_host_writer_race_with_cutover(int width)
    {
        using var host = await StartAsync(width: width);
        using var other = await StartAsync(host.Services.GetRequiredService<IEdgePaths>().Data, width: width);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        using var snapshot = await index.OpenAsync(cancellationToken: Token);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Generator.OnCall = () =>
        {
            started.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(20), Token));
        };
        var old = Task.Run(() => HitAsync(snapshot), Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Task<int>? racing = null;
        try
        {
            await index.RebuildAsync(Request(Source(text: "orchid blue")) with
            {
                Progress = new Checkpoint(_ => racing ??= other.Pipeline.RemoveSourceAsync("files", ct: Token)),
            }, cancellationToken: Token);
            using var newRead = await index.OpenAsync(cancellationToken: Token);
            Assert.Equal("orchid blue", await HitAsync(newRead));
            Assert.Equal("orchid blue", await HitAsync(newRead, hybrid: true));
            Assert.NotNull(racing);
            await Assert.ThrowsAsync<EdgeIngestionException>(() => racing);
        }
        finally
        {
            release.Set();
        }

        Assert.Equal("orchid amber", await old.ConfigureAwait(true));
    }

    [Fact]
    public async Task Refuses_schema_drift_during_suspension()
    {
        using var host = await StartAsync();
        var index = host.Services.GetRequiredService<IngestionIndex>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            index.RebuildAsync(Request(Source()) with { Progress = new Checkpoint(_ => stop.Cancel()) },
                cancellationToken: stop.Token));
        var pending = Assert.Single(await index.ListAsync(cancellationToken: Token), g => g.State == "Building");
        using var db = await host.Database.OpenConnectionAsync(Token);
        await db.ExecuteAsync($"ALTER TABLE {pending.PhysicalName} ADD COLUMN unexpected TEXT", cancellationToken: Token);
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RebuildAsync(Request(Source()), cancellationToken: Token));
        Assert.Equal("original", Assert.Single(await index.ListAsync(cancellationToken: Token), g => g.State == "Active").Id);
    }

    [Fact]
    public async Task Missing_original_model_blocks_rollback_but_never_blocks_the_new_active_model()
    {
        using var host = await StartAsync();
        var root = host.Services.GetRequiredService<IEdgePaths>().Data;
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var active = await index.RebuildAsync(Request(Source(text: "orchid blue")), cancellationToken: Token);
        using var next = IngestionTestHost.Build(edge =>
        {
            edge.AddVectorStore().AddIngestion(1, o => o.Model = o.Model with { EmbeddingRevision = "recording-v1" })
                .AddIndexMigrations(3);
            edge.Services.AddKeyedSingleton("b", host.Services.GetRequiredKeyedService<IndexProfile>("b"));
        }, root: root);
        var restored = next.GetRequiredService<IngestionIndex>();
        using var reader = await restored.OpenAsync(cancellationToken: Token);
        Assert.Equal("orchid blue", await HitAsync(reader));
        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() => restored.RollbackAsync(active.Id, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionEmbeddingGeneratorMissing, error.Code);
    }

    [Fact]
    public async Task Sparse_rebuild_preserves_exact_rows_fts_and_knn_while_packing_vector_chunks()
    {
        using var host = await StartAsync(configure: o =>
            o.Model = o.Model with { EmbeddingRevision = "target" }, distinct: true);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var full = new RecordingSource("catalog");
        var sparse = new RecordingSource("catalog");
        for (var n = 0; n < 512; n++)
        {
            var id = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var text = (n % 20 == 0 ? "orchid " : "pine ") + id;
            full.Add(id, text);
            if (n % 10 == 0)
            {
                sparse.Add(id, text);
            }
        }

        await host.Pipeline.RunAsync(full, cancellationToken: Token);
        await host.Pipeline.RunAsync(sparse, cancellationToken: Token);
        using var db = await host.Database.OpenConnectionAsync(Token);
        using var old = await index.OpenAsync(cancellationToken: Token);
        var published = await index.RebuildAsync(new IndexRebuild("b", [sparse],
            [new("orchid 0", "catalog", "0")]), cancellationToken: Token);
        using var fresh = await index.OpenAsync(cancellationToken: Token);
        Assert.Equal(published.Id, fresh.Generation.Id);
        var before = await CompareAsync(old);
        var after = await CompareAsync(fresh);
        Assert.Equal(52, before.Rows.Count);
        Assert.Equal(26, before.Fts.Count);
        Assert.Equal(10, before.Hits.Count);
        Assert.Equal(before.Rows, after.Rows);
        Assert.Equal(before.Fts, after.Fts);
        Assert.Equal(before.Hits, after.Hits);
        Assert.Equal(2, before.Chunks);
        Assert.Equal(1, after.Chunks);

        async Task<(IReadOnlyList<string> Rows, IReadOnlyList<string> Fts, List<string> Hits, int Chunks)>
            CompareAsync(IndexSnapshot snapshot)
        {
            var name = snapshot.Generation.PhysicalName;
            var schema = (EdgeVectorSchema)snapshot.Collection.GetService(typeof(EdgeVectorSchema))!;
            var rows = await db.QueryAsync(
                $"SELECT d.key||d.text||hex(v.embedding) FROM {name} d JOIN {name}_vec v ON v.rowid=d.{schema.RowIdColumn} ORDER BY d.key",
                r => r.GetString(0), cancellationToken: Token).ConfigureAwait(true);
            var matches = await db.QueryAsync(
                $"SELECT d.key FROM {name} d JOIN {name}_fts f ON f.rowid=d.{schema.RowIdColumn} WHERE {name}_fts MATCH 'orchid' ORDER BY d.key",
                r => r.GetString(0), cancellationToken: Token).ConfigureAwait(true);
            var hits = new List<string>();
            await foreach (var hit in snapshot.Collection.SearchAsync("orchid 0", 10, cancellationToken: Token).ConfigureAwait(true))
            {
                hits.Add(IngestedChunk.FromRecord(hit.Record).Key);
            }

            var storage = await db.ScalarAsync<int>($"SELECT count(*) FROM {name}_vec_chunks", cancellationToken: Token).ConfigureAwait(true);
            return (rows, matches, hits, storage);
        }
    }

    [Fact]
    public async Task Sleep_blocks_new_staging_until_resume()
    {
        using var host = await StartAsync();
        var lifecycle = host.Services.GetRequiredService<Qavren.Edge.Lifecycle.IEdgeLifecycle>();
        var index = host.Services.GetRequiredService<IngestionIndex>();
        await lifecycle.RaiseSleepingAsync(Token);
        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            index.RebuildAsync(Request(Source()), cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionRunAlreadyActive, error.Code);
        await lifecycle.RaiseResumedAsync(Token);
        Assert.Equal("Active", (await index.RebuildAsync(Request(Source()), cancellationToken: Token)).State);
    }

    [Fact]
    public async Task Lost_identity_marker_before_publication_cannot_replace_the_active_index()
    {
        using var host = await StartAsync();
        var index = host.Services.GetRequiredService<IngestionIndex>();
        using var db = await host.Database.OpenConnectionAsync(Token);
        var request = Request(Source()) with
        {
            Progress = new Checkpoint(value =>
            {
                if (value.State == "Validating")
                {
                    using var sql = db.CreateCommand();
                    sql.CommandText = "DELETE FROM qedge_ingest_meta WHERE key=$key";
                    sql.Parameters.AddWithValue("$key", "active_embedding:" + value.PhysicalName);
                    Assert.Equal(1, sql.ExecuteNonQuery());
                }
            }),
        };
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RebuildAsync(request, cancellationToken: Token));
        Assert.Equal("original", Assert.Single(await index.ListAsync(cancellationToken: Token), g => g.State == "Active").Id);
    }

    [Fact]
    public async Task Unverified_model_never_stages_or_generates()
    {
        using var host = await StartAsync(available: false);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var plan = await index.PlanAsync(Request(Source()), cancellationToken: Token);
        Assert.False(plan.Ready);
        Assert.False(plan.ModelAvailable);
        await Assert.ThrowsAsync<EdgeIngestionException>(() => index.RebuildAsync(Request(Source()), cancellationToken: Token));
        Assert.Single(await index.ListAsync(cancellationToken: Token));
        var generator = Assert.IsType<RecordingEmbeddingGenerator>(
            host.Services.GetRequiredKeyedService<IndexProfile>("b").Generator);
        Assert.Empty(generator.Calls);
    }

    [Fact]
    public async Task Discard_never_drops_an_unowned_fts_table_on_a_vector_only_generation()
    {
        using var host = await StartAsync(configure: o => o.FullTextIndexed = false);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var staged = await index.RebuildAsync(Request(Source()), cancellationToken: Token);
        await index.RollbackAsync(staged.Id, cancellationToken: Token);
        using var db = await host.Database.OpenConnectionAsync(Token);
        await db.ExecuteAsync($"CREATE TABLE {staged.PhysicalName}_fts(x)", cancellationToken: Token);
        await index.DiscardAsync(staged.Id, cancellationToken: Token);
        Assert.Equal(1, await db.ScalarAsync<int>("SELECT count(*) FROM sqlite_schema WHERE name=$name",
            [new("$name", staged.PhysicalName + "_fts")], Token));
    }

    [Fact]
    public async Task Opted_in_diagnostics_count_the_active_generation()
    {
        using var host = await StartAsync(configure: o => o.IncludeCountsInDiagnostics = true);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var active = await index.RebuildAsync(Request(Source()), cancellationToken: Token);
        var report = host.Services.GetServices<Qavren.Edge.Diagnostics.IEdgeDiagnosticsContributor>()
            .Single(c => c.ComponentName == "Qavren.Edge.Ingestion").Describe();
        Assert.Equal("1", report["documents"]);
        Assert.Equal(active.Id, report["activeGeneration"]);
    }

    [Fact]
    public async Task Interrupted_window_stays_private_and_resumes_after_host_restart()
    {
        using var host = await StartAsync(configure: o => o.WriteBatchSize = 1);
        await host.Pipeline.RunAsync(Source(), cancellationToken: Token);
        var index = host.Services.GetRequiredService<IngestionIndex>();
        var request = Request(Source(text: Integration.Prose.Document(6, 150)));
        var generator = Assert.IsType<RecordingEmbeddingGenerator>(
            host.Services.GetRequiredKeyedService<IndexProfile>("b").Generator);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        generator.OnCall = () =>
        {
            if (generator.CallCount == 2)
            {
                stop.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            index.RebuildAsync(request, cancellationToken: stop.Token));
        var pending = Assert.Single(await index.ListAsync(cancellationToken: Token), row => row.State == "Building");
        Assert.Equal(0, pending.CompletedSources);
        Assert.True(await host.State().ChunkCountAsync(pending.PhysicalName, Token) > 0);
        Assert.Null(await host.State().GetDocumentAsync(pending.PhysicalName, "files", "one", Token));
        using var next = await StartAsync(host.Services.GetRequiredService<IEdgePaths>().Data);
        var resumed = next.Services.GetRequiredService<IngestionIndex>();
        using var old = await resumed.OpenAsync(cancellationToken: Token);
        Assert.Equal("orchid amber", await HitAsync(old));
        Assert.Equal(pending.Id, (await resumed.RebuildAsync(request, cancellationToken: Token)).Id);
        Assert.Equal(1, (await next.Pipeline.GetStatusAsync(ct: Token)).IndexedCount);
    }
}
