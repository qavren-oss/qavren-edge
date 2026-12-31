using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DataIngestion;
using Qavren.Edge.Hosting;
using Qavren.Edge.Sqlite;
using Xunit;

namespace Qavren.Edge.Ingestion.DataIngestion.Tests;

/// <summary>
/// Spec 14.4: a REAL MEDI <see cref="IngestionPipeline{T}"/> over <see cref="EdgeChunkerMediAdapter"/>
/// and <see cref="EdgeVectorStoreMediWriter"/>, fed by the fifteen-line reader in
/// <see cref="MarkdownExtractorReader"/>, writes into SP3's collection and the result is searchable
/// through SP2. That is the only proof the ecosystem claim is true rather than aspirational.
/// </summary>
public sealed class ConformanceTests
{
    private const string Markdown = """
        # Alpha

        The quick brown fox jumps over the lazy dog.

        ## Beta

        Pack my box with five dozen liquor jugs.

        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Two tiny sections must stay two chunks, so the merge-up rule is off for this corpus.</summary>
    private static void NoMerge(ChunkOptions options)
    {
        options.MergeShortSections = false;
        options.MinTokens = 1;
    }

    /// <summary>MEDI reports per-document failures as results, not throws; surface them as the real cause.</summary>
    private static async Task RunAsync(IngestionPipeline<string> pipeline, FileInfo file)
    {
        await foreach (var result in pipeline.ProcessAsync([file], Token).ConfigureAwait(false))
        {
            if (!result.Succeeded)
            {
                throw new InvalidOperationException($"MEDI failed on '{result.DocumentId}'.", result.Exception);
            }
        }
    }

    [Fact]
    public async Task Malformed_ids_are_rejected_before_MEDI_reads_or_writes_keys()
    {
        using var host = await MediTestHost.StartAsync();
        Assert.Throws<ArgumentException>(() => new EdgeVectorStoreMediWriter(host.Collection, host.Generator, "s\uDC00"));
        using var writer = new EdgeVectorStoreMediWriter(host.Collection, host.Generator, "medi");
        var chunk = new IngestionChunk<string>("text", new IngestionDocument("d\uD800"), null);
        await Assert.ThrowsAsync<ArgumentException>(() => writer.WriteAsync(new[] { chunk }.ToAsyncEnumerable(), Token));
        Assert.Equal(0, host.Generator.CallCount);
    }

    [Fact]
    public async Task A_different_MEDI_generator_fails_before_embedding()
    {
        using var host = await MediTestHost.StartAsync();
        var other = new RecordingEmbeddingGenerator();
        using var writer = new EdgeVectorStoreMediWriter(host.Collection, other, sourceId: "medi");
        await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(AsyncEnumerable.Empty<IngestionChunk<string>>(), Token));
        Assert.Equal(0, other.CallCount);
    }

    [Fact]
    public async Task A_real_MEDI_pipeline_writes_into_the_SP3_collection_and_SP2_finds_it()
    {
        using var host = await MediTestHost.StartAsync();
        var reader = new MarkdownExtractorReader();
        var chunker = new EdgeChunkerMediAdapter(
            new MarkdownHeadingChunker(), host.ResolvedChunking(NoMerge), host.Tokenizer);
        using var writer = new EdgeVectorStoreMediWriter(
            host.Collection, host.Generator, sourceId: "medi", tokenizer: host.Tokenizer);

        var file = await WriteFileAsync(host, "alpha.md", Markdown);
        using (var pipeline = new IngestionPipeline<string>(reader, chunker, writer, options: null, host.LoggerFactory))
        {
            await RunAsync(pipeline, file);
        }

        var identifier = Assert.Single(reader.Identifiers);
        Assert.Equal(1, host.Generator.CallCount);

        // The rows carry SP3's schema, the identifier MEDI assigned, and our source id.
        var rows = await ReadRowsAsync(host.Database, identifier);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("medi", r.SourceId));
        Assert.Contains(rows, r => r.Text.Contains("quick brown fox", StringComparison.Ordinal) && r.Breadcrumb == "Alpha");
        Assert.Contains(rows, r => r.Text.Contains("liquor jugs", StringComparison.Ordinal) && r.Breadcrumb == "Alpha › Beta");
        Assert.All(rows, r => Assert.Equal("markdown", r.ExtractorId));
        Assert.All(rows, r => Assert.Equal(IngestionMediaTypes.Markdown, r.MediaType));

        // And SP2 searches it: KNN over the embed text's deterministic vector lands on the row.
        var target = rows.Single(r => r.Text.Contains("liquor jugs", StringComparison.Ordinal));
        var query = new ReadOnlyMemory<float>(RecordingEmbeddingGenerator.VectorFor("Alpha › Beta\n\n" + target.Text));
        var hits = new List<IngestedChunk>();
        await foreach (var hit in host.Collection.SearchAsync(query, top: 1, options: null, Token))
        {
            hits.Add(IngestedChunk.FromRecord(hit.Record));
        }

        var best = Assert.Single(hits);
        Assert.Equal(target.Key, best.Key);
        Assert.Equal(identifier, best.DocumentId);
    }

    [Fact]
    public async Task A_second_pass_is_a_full_rewrite_and_leaves_no_stale_row()
    {
        using var host = await MediTestHost.StartAsync();
        var reader = new MarkdownExtractorReader();
        var chunker = new EdgeChunkerMediAdapter(
            new MarkdownHeadingChunker(), host.ResolvedChunking(NoMerge), host.Tokenizer);
        using var writer = new EdgeVectorStoreMediWriter(host.Collection, host.Generator, sourceId: "medi");

        var file = await WriteFileAsync(host, "beta.md", Markdown);
        using var pipeline = new IngestionPipeline<string>(reader, chunker, writer, options: null, host.LoggerFactory);
        await RunAsync(pipeline, file);
        var before = await ReadRowsAsync(host.Database, reader.Identifiers[0]);
        Assert.Equal(2, before.Count);

        // Drop the second section and add a third: one chunk gone, one kept, one new.
        await File.WriteAllTextAsync(
            file.FullName,
            "# Alpha\n\nThe quick brown fox jumps over the lazy dog.\n\n## Gamma\n\nSphinx of black quartz, judge my vow.\n",
            Token);
        await RunAsync(pipeline, file);

        var after = await ReadRowsAsync(host.Database, reader.Identifiers[0]);
        Assert.Equal(2, after.Count);
        Assert.DoesNotContain(after, r => r.Text.Contains("liquor jugs", StringComparison.Ordinal));
        Assert.Contains(after, r => r.Text.Contains("black quartz", StringComparison.Ordinal));

        // The unchanged chunk keeps SP3's identity - the same key IIngestionPipeline would derive.
        var keptBefore = before.Single(r => r.Text.Contains("quick brown fox", StringComparison.Ordinal));
        var keptAfter = after.Single(r => r.Text.Contains("quick brown fox", StringComparison.Ordinal));
        Assert.Equal(keptBefore.Key, keptAfter.Key);

        // Full rewrite, as documented: BOTH passes embedded every chunk. No hash gate skipped anything.
        Assert.Equal(2, host.Generator.CallCount);
        Assert.Equal(2, host.Generator.Calls[1].Count);
    }

    [Fact]
    public async Task The_writer_refuses_a_collection_that_is_not_SP2s()
    {
        using var host = await MediTestHost.StartAsync();
        var foreign = new ForeignCollection();

        var error = Assert.Throws<ArgumentException>(
            () => new EdgeVectorStoreMediWriter(foreign, host.Generator, "medi"));
        Assert.Equal("collection", error.ParamName);
    }

    [Fact]
    public async Task Declared_metadata_is_written_and_a_chunk_without_its_access_value_is_refused()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access), new("title")];
        using var host = await MediTestHost.StartAsync(o =>
        {
            o.MetadataFields.Add(fields[0]);
            o.MetadataFields.Add(fields[1]);
            o.MetadataMigrationVersion = 3;
        });
        using var collection = host.Store.GetDynamicCollection("chunks", IngestionSchema.BuildDefinition(
            384, Microsoft.Extensions.VectorData.DistanceFunction.CosineDistance, fullTextIndexed: true, fields));
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        var document = new IngestionDocument("doc");

        var chunk = new IngestionChunk<string>("alpha", document, null);
        chunk.Metadata["tenant"] = "red";
        await writer.WriteAsync(new[] { chunk }.ToAsyncEnumerable(), Token);
        Assert.Equal("red|", await TenantAndTitleAsync());

        // The same document again, now with nothing the host vouches for: it leaves the index.
        var calls = host.Generator.CallCount;
        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(new[] { new IngestionChunk<string>("alpha", document, null) }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, error.Code);
        Assert.Equal(calls, host.Generator.CallCount);
        Assert.Equal(string.Empty, await TenantAndTitleAsync());

        // A changed restriction removes the stored chunk even when the rewrite never gets its vectors.
        await writer.WriteAsync(new[] { Chunk("alpha", "red") }.ToAsyncEnumerable(), Token);
        host.Generator.FailAlways = new InvalidOperationException("the model is gone");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.WriteAsync(new[] { Chunk("alpha, rewritten", "green") }.ToAsyncEnumerable(), Token));
        Assert.Equal(string.Empty, await TenantAndTitleAsync());

        // An access value is the document's: two chunks that disagree are refused like a missing one.
        host.Generator.FailAlways = null;
        await writer.WriteAsync(new[] { Chunk("alpha", "red") }.ToAsyncEnumerable(), Token);
        Assert.Single(await ReadRowsAsync(host.Database, "doc"));
        var mixed = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(new[] { Chunk("alpha", "red"), Chunk("beta", "blue") }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, mixed.Code);
        Assert.Empty(await ReadRowsAsync(host.Database, "doc"));

        IngestionChunk<string> Chunk(string text, string tenant)
        {
            var made = new IngestionChunk<string>(text, document, null);
            made.Metadata["tenant"] = tenant;
            return made;
        }

        async Task<string> TenantAndTitleAsync()
        {
            var connection = await host.Database.OpenConnectionAsync(Token).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                return string.Join(',', await connection.QueryAsync(
                    "SELECT \"tenant\" || '|' || coalesce(\"title\", '') FROM \"chunks\"",
                    reader => reader.GetString(0),
                    cancellationToken: Token).ConfigureAwait(false));
            }
        }
    }

    [Theory]
    [InlineData("green", false)]
    [InlineData("green", true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task Access_changes_take_effect_before_the_producer_can_interrupt_the_batch(
        string? replacement, bool cancelProducer)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);

        if (replacement is null)
        {
            var error = await Assert.ThrowsAsync<EdgeIngestionException>(() => writer.WriteAsync(Interrupted(), stop.Token));
            Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, error.Code);
            Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
        }
        else
        {
            if (cancelProducer)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WriteAsync(Interrupted(), stop.Token));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(Interrupted(), stop.Token));
            }

            Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
        }

        Assert.Equal(1, host.Generator.CallCount);

        async IAsyncEnumerable<IngestionChunk<string>> Interrupted()
        {
            yield return TenantChunk("doc", replacement);
            if (cancelProducer)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
            }

            throw new InvalidOperationException("the producer failed");
        }
    }

    [Theory]
    [InlineData("green")]
    [InlineData(null)]
    public async Task Access_changes_take_effect_when_the_producer_cancels_as_it_yields(string? replacement)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);

        if (replacement is null)
        {
            var error = await Assert.ThrowsAsync<EdgeIngestionException>(() => writer.WriteAsync(Chunks(), stop.Token));
            Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, error.Code);
            Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WriteAsync(Chunks(), stop.Token));
            Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
        }

        async IAsyncEnumerable<IngestionChunk<string>> Chunks()
        {
            await stop.CancelAsync().ConfigureAwait(false);
            yield return TenantChunk("doc", replacement);
        }
    }

    [Fact]
    public async Task Changed_access_deletes_only_different_or_null_rows_before_the_producer_resumes()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);

        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            var columns = await connection.QueryAsync(
                "SELECT name FROM pragma_table_info('chunks') WHERE name NOT IN ('_rowid', 'key', 'tenant')",
                reader => reader.GetString(0),
                cancellationToken: Token);
            var names = string.Join(", ", columns.Select(c => "\"" + c.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
            await connection.ExecuteAsync(
                $"""
                 INSERT INTO chunks ("key", tenant, {names})
                 SELECT 'matching', 'green', {names} FROM chunks WHERE document_id = 'doc';
                 INSERT INTO chunks ("key", tenant, {names})
                 SELECT 'null-value', NULL, {names} FROM chunks WHERE document_id = 'doc' AND "key" = 'matching';
                 """,
                cancellationToken: Token);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(Interrupted(), Token));
        Assert.Equal("matching", Assert.Single(await ReadRowsAsync(host.Database, "doc")).Key);

        async IAsyncEnumerable<IngestionChunk<string>> Interrupted()
        {
            yield return TenantChunk("doc", "green");
            Assert.Equal("matching", Assert.Single(await ReadRowsAsync(host.Database, "doc").ConfigureAwait(false)).Key);
            throw new InvalidOperationException("producer failed");
        }
    }

    [Fact]
    public async Task Unchanged_access_keeps_stored_rows_when_the_producer_fails()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        var key = Assert.Single(await ReadRowsAsync(host.Database, "doc")).Key;

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(Interrupted(), Token));
        Assert.Equal(key, Assert.Single(await ReadRowsAsync(host.Database, "doc")).Key);
        Assert.Equal("red", await ReadTenantAsync(host.Database));

        static async IAsyncEnumerable<IngestionChunk<string>> Interrupted()
        {
            yield return TenantChunk("doc", "red");
            await Task.Yield();
            throw new InvalidOperationException("producer failed");
        }
    }

    [Theory]
    [InlineData(7L, true)]
    [InlineData(8L, false)]
    public async Task Long_access_preserves_matching_rows_and_revokes_changed_rows_before_producer_resumes(
        long replacement, bool remains)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access) { Type = typeof(long) }];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { Chunk(7L) }.ToAsyncEnumerable(), Token);
        var originalKey = Assert.Single(await ReadRowsAsync(host.Database, "doc")).Key;

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(Interrupted(), Token));
        var rows = await ReadRowsAsync(host.Database, "doc");
        if (remains)
        {
            Assert.Equal(originalKey, Assert.Single(rows).Key);
        }
        else
        {
            Assert.Empty(rows);
        }

        async IAsyncEnumerable<IngestionChunk<string>> Interrupted()
        {
            yield return Chunk(replacement);
            var stored = await ReadRowsAsync(host.Database, "doc").ConfigureAwait(false);
            Assert.Equal(remains ? 1 : 0, stored.Count);
            throw new InvalidOperationException("producer failed");
        }

        static IngestionChunk<string> Chunk(long tenant)
        {
            var chunk = TenantChunk("doc", null);
            chunk.Metadata["tenant"] = tenant;
            return chunk;
        }
    }

    [Fact]
    public async Task Selected_metadata_is_snapshotted_before_the_producer_resumes()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access), new("title")];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };

        await writer.WriteAsync(Chunks(), Token);

        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            Assert.Equal("green|Original", await connection.ScalarAsync<string>(
                "SELECT tenant || '|' || title FROM chunks", cancellationToken: Token));
        }

        static async IAsyncEnumerable<IngestionChunk<string>> Chunks()
        {
            var chunk = TenantChunk("doc", "green");
            chunk.Metadata["title"] = "Original";
            yield return chunk;
            await Task.Yield();
            chunk.Metadata["tenant"] = "red";
            chunk.Metadata["title"] = "Changed";
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collection_model_must_include_metadata_with_the_declared_type(bool wrongType)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        IngestionMetadataField[] modelFields = wrongType
            ? [new("tenant", IngestionMetadataKind.Access) { Type = typeof(long) }]
            : [];
        using var collection = OpenMetadataCollection(host, modelFields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };

        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() =>
            writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        Assert.Contains("tenant", error.Message, StringComparison.Ordinal);
        Assert.Contains("BuildDefinition", error.Message, StringComparison.Ordinal);
        Assert.Contains("four-argument", error.Message, StringComparison.Ordinal);
        Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
        Assert.Equal(0, host.Generator.CallCount);
    }

    [Fact]
    public async Task Collection_wrapper_without_model_service_accepts_no_metadata_but_rejects_undeclared_columns()
    {
        using var host = await MediTestHost.StartAsync();
        using var collection = host.Collection;
        using var seed = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi");
        await seed.WriteAsync(AsyncEnumerable.Empty<IngestionChunk<string>>(), Token);
        using var wrapper = new ServiceOverrideCollection(collection) { HideModel = true };
        using var writer = new EdgeVectorStoreMediWriter(wrapper, host.Generator, "medi");
        await writer.WriteAsync(new[] { TenantChunk("doc", null) }.ToAsyncEnumerable(), Token);
        Assert.Single(await ReadRowsAsync(host.Database, "doc"));

        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync("ALTER TABLE chunks ADD COLUMN tenant TEXT", cancellationToken: Token);
        }

        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() =>
            writer.WriteAsync(new[] { TenantChunk("other", null) }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        Assert.Contains("tenant", error.Message, StringComparison.Ordinal);
        Assert.Empty(await ReadRowsAsync(host.Database, "other"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid-kind")]
    [InlineData("extra")]
    [InlineData("wrong-type")]
    public async Task Invalid_or_mismatched_declarations_fail_before_reading_chunks(string mismatch)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var seed = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await seed.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        var calls = host.Generator.CallCount;
        var read = false;
        IngestionMetadataField[] declarations = mismatch switch
        {
            "missing" => [],
            "invalid-kind" => [new("tenant", (IngestionMetadataKind)42)],
            "extra" => [fields[0], new("unknown")],
            "wrong-type" => [new("tenant", IngestionMetadataKind.Access) { Type = typeof(long) }],
            _ => throw new InvalidOperationException(mismatch),
        };
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi")
        {
            MetadataFields = declarations,
        };

        await Assert.ThrowsAsync<EdgeConfigurationException>(() => writer.WriteAsync(Chunks(), Token));
        Assert.False(read);
        Assert.Equal(calls, host.Generator.CallCount);
        Assert.Equal("red", await ReadTenantAsync(host.Database));

        async IAsyncEnumerable<IngestionChunk<string>> Chunks()
        {
            read = true;
            yield return TenantChunk("doc", "green");
            await Task.Yield();
        }
    }

    [Theory]
    [InlineData(IngestionMetadataKind.Access, IngestionMetadataKind.Display, "chunks")]
    [InlineData(IngestionMetadataKind.Access, IngestionMetadataKind.Display, "CHUNKS")]
    [InlineData(IngestionMetadataKind.Display, IngestionMetadataKind.Access, "chunks")]
    public async Task A_kind_other_than_the_registered_one_is_refused_before_reading_chunks(
        IngestionMetadataKind registered, IngestionMetadataKind declared, string name)
    {
        IngestionMetadataField[] fields = [new("tenant", registered)];
        using var host = await StartMetadataHostAsync(fields);
        using var seeded = OpenMetadataCollection(host, fields);
        using var seed = new EdgeVectorStoreMediWriter(seeded, host.Generator, "medi") { MetadataFields = fields };
        await seed.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);

        IngestionMetadataField[] other = [new("tenant", declared)];
        using var collection = OpenMetadataCollection(host, other, name);
        var error = await RefusedKindAsync(host, collection, other);

        Assert.Contains("'tenant'", error, StringComparison.Ordinal);
        Assert.Contains(registered.ToString(), error, StringComparison.Ordinal);
        Assert.Contains(declared.ToString(), error, StringComparison.Ordinal);
        Assert.Equal("red", await ReadTenantAsync(host.Database));
    }

    [Fact]
    public async Task A_document_cannot_supply_its_own_access_value_through_a_display_declaration()
    {
        using var host = await StartMetadataHostAsync([new("tenant", IngestionMetadataKind.Access)]);
        IngestionMetadataField[] display = [new("tenant")];
        using var collection = OpenMetadataCollection(host, display);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = display };

        // The host supplies nothing; the document says it belongs to "red".
        var document = EdgeDocumentConverter.ToMedi(new ExtractedDocument(
            "doc", "plain", 1, IngestionMediaTypes.PlainText, "text", [],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "red" }));
        var chunk = new IngestionChunk<string>("text", document, null);

        await Assert.ThrowsAsync<EdgeConfigurationException>(() =>
            writer.WriteAsync(new[] { chunk }.ToAsyncEnumerable(), Token));
        Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
    }

    [Theory]
    [InlineData(IngestionMetadataKind.Access, false)]
    [InlineData(IngestionMetadataKind.Access, true)]
    [InlineData(IngestionMetadataKind.Display, false)]
    [InlineData(IngestionMetadataKind.Display, true)]
    public async Task A_collection_no_registration_recorded_kinds_for_is_refused(
        IngestionMetadataKind kind, bool anotherCollectionHasThem)
    {
        IngestionMetadataField[] fields = [new("tenant", kind)];
        using var host = await StartMetadataHostAsync(anotherCollectionHasThem ? fields : []);
        using var collection = OpenMetadataCollection(host, fields, "notes");
        await collection.EnsureCollectionExistsAsync(Token);

        var error = await RefusedKindAsync(host, collection, fields);

        Assert.Contains("'tenant'", error, StringComparison.Ordinal);
        Assert.Contains("no record", error, StringComparison.Ordinal);
        Assert.Contains("AddIngestion", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_collections_with_their_own_prefixes_are_each_checked_against_their_own_kind()
    {
        IngestionMetadataField[] access = [new("tenant", IngestionMetadataKind.Access)];
        IngestionMetadataField[] display = [new("tenant")];
        using var host = await StartMetadataHostAsync(access, configureEdge: edge => edge.AddIngestion(4, o =>
        {
            o.CollectionName = "notes";
            o.StateTablePrefix = "notes_state";
            o.Model = o.Model with { EmbeddingRevision = "recording-v1" };
            o.MetadataFields.Add(display[0]);
            o.MetadataMigrationVersion = 6;
        }));
        using var chunks = OpenMetadataCollection(host, access);
        using var notes = OpenMetadataCollection(host, display, "notes");

        using (var writer = new EdgeVectorStoreMediWriter(chunks, host.Generator, "medi") { MetadataFields = access })
        {
            await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        }

        using (var writer = new EdgeVectorStoreMediWriter(notes, host.Generator, "medi") { MetadataFields = display })
        {
            await writer.WriteAsync(new[] { TenantChunk("doc", null) }.ToAsyncEnumerable(), Token);
        }

        await RefusedKindAsync(host, chunks, display);
        await RefusedKindAsync(host, notes, access);
    }

    [Fact]
    public async Task Writer_freezes_the_callers_metadata_declarations()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        fields[0] = new("tenant");

        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(new[] { TenantChunk("doc", null) }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, error.Code);
        Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
    }

    [Fact]
    public async Task Undeclared_metadata_columns_are_named_with_their_types()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                "ALTER TABLE chunks ADD COLUMN retired TEXT; ALTER TABLE chunks ADD COLUMN old_count INTEGER",
                cancellationToken: Token);
        }

        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() =>
            writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        Assert.Contains("retired", error.Message, StringComparison.Ordinal);
        Assert.Contains("TEXT", error.Message, StringComparison.Ordinal);
        Assert.Contains("old_count", error.Message, StringComparison.Ordinal);
        Assert.Contains("INTEGER", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_wrong_affinity_metadata_column_is_named(bool wrongType)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync("ALTER TABLE chunks DROP COLUMN tenant", cancellationToken: Token);
            if (wrongType)
            {
                await connection.ExecuteAsync("ALTER TABLE chunks ADD COLUMN tenant INTEGER", cancellationToken: Token);
            }
        }

        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() =>
            writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        Assert.Contains("tenant", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NOCASE")]
    [InlineData("RTRIM")]
    public async Task Inexact_text_access_collation_is_refused_before_reading_chunks(string collation)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                $"ALTER TABLE chunks DROP COLUMN tenant; ALTER TABLE chunks ADD COLUMN tenant TEXT COLLATE {collation}",
                cancellationToken: Token);
        }

        var read = false;
        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() => writer.WriteAsync(Chunks(), Token));
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        Assert.Contains("tenant", error.Message, StringComparison.Ordinal);
        Assert.Contains("BINARY", error.Message, StringComparison.Ordinal);
        Assert.Contains("not known to compare as BINARY", error.Message, StringComparison.Ordinal);
        Assert.Contains("new name", error.Message, StringComparison.Ordinal);
        Assert.Contains("drop", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(read);
        Assert.Equal(0, host.Generator.CallCount);

        async IAsyncEnumerable<IngestionChunk<string>> Chunks()
        {
            read = true;
            yield return TenantChunk("doc", "acme");
            await Task.Yield();
        }
    }

    [Fact]
    public async Task Default_binary_text_access_collation_is_accepted()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };

        await writer.WriteAsync(new[] { TenantChunk("doc", "acme") }.ToAsyncEnumerable(), Token);
        Assert.Single(await ReadRowsAsync(host.Database, "doc"));
        Assert.Equal("acme", await ReadTenantAsync(host.Database));
    }

    [Fact]
    public async Task Inexact_display_collation_remains_supported()
    {
        IngestionMetadataField[] fields = [new("tenant")];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                "ALTER TABLE chunks DROP COLUMN tenant; ALTER TABLE chunks ADD COLUMN tenant TEXT COLLATE NOCASE",
                cancellationToken: Token);
        }

        await writer.WriteAsync(new[] { TenantChunk("doc", "acme") }.ToAsyncEnumerable(), Token);
        Assert.Single(await ReadRowsAsync(host.Database, "doc"));
        Assert.Equal("acme", await ReadTenantAsync(host.Database));
    }

    [Fact]
    public async Task Columns_with_non_metadata_affinity_do_not_block_the_writer()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                "ALTER TABLE chunks ADD COLUMN score REAL; ALTER TABLE chunks ADD COLUMN amount NUMERIC; " +
                "ALTER TABLE chunks ADD COLUMN payload BLOB",
                cancellationToken: Token);
        }

        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        Assert.Single(await ReadRowsAsync(host.Database, "doc"));
        Assert.Equal("red", await ReadTenantAsync(host.Database));
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("title")]
    public async Task Unreadable_selected_metadata_revokes_the_document(string field)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access), new("title")];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };

        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        var chunk = TenantChunk("doc", "red");
        using (var json = JsonDocument.Parse("\"unreadable\""))
        {
            chunk.Metadata[field] = json.RootElement;
        }

        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(new[] { chunk }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, error.Code);
        Assert.IsType<ObjectDisposedException>(error.InnerException);
        Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
    }

    [Fact]
    public async Task Unreadable_display_only_metadata_preserves_the_document_and_original_error()
    {
        IngestionMetadataField[] fields = [new("title")];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", null) }.ToAsyncEnumerable(), Token);
        var oldKey = Assert.Single(await ReadRowsAsync(host.Database, "doc")).Key;
        var chunk = TenantChunk("doc", null);
        using (var json = JsonDocument.Parse("\"unreadable\""))
        {
            chunk.Metadata["title"] = json.RootElement;
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            writer.WriteAsync(new[] { chunk }.ToAsyncEnumerable(), Token));
        Assert.Equal(oldKey, Assert.Single(await ReadRowsAsync(host.Database, "doc")).Key);
    }

    [Fact]
    public async Task Access_key_read_failure_reports_that_stored_chunks_may_be_exposed()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);

        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() => writer.WriteAsync(Chunks(), Token));
        Assert.Equal(EdgeErrorCode.IngestionCheckpointWriteFailed, error.Code);
        Assert.Equal("medi", error.SourceId);
        Assert.Equal("doc", error.DocumentId);
        Assert.Contains("old value", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<SqliteException>(error.InnerException);

        async IAsyncEnumerable<IngestionChunk<string>> Chunks()
        {
            var connection = await host.Database.OpenConnectionAsync(Token).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                await connection.ExecuteAsync("ALTER TABLE chunks RENAME TO unavailable", cancellationToken: Token)
                    .ConfigureAwait(false);
                try
                {
                    yield return TenantChunk("doc", "green");
                }
                finally
                {
                    await connection.ExecuteAsync("ALTER TABLE unavailable RENAME TO chunks", cancellationToken: Token)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("green")]
    public async Task Access_enforcement_failure_reports_the_document_may_remain_exposed(string? replacement)
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                "CREATE TRIGGER refuse_delete BEFORE DELETE ON chunks BEGIN SELECT RAISE(ABORT, 'refused'); END",
                cancellationToken: Token);
        }

        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(new[] { TenantChunk("doc", replacement) }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionCheckpointWriteFailed, error.Code);
        Assert.Equal("medi", error.SourceId);
        Assert.Equal("doc", error.DocumentId);
        Assert.Contains("old value", error.Message, StringComparison.OrdinalIgnoreCase);
        if (replacement is null)
        {
            var causes = Assert.IsType<AggregateException>(error.InnerException).InnerExceptions;
            Assert.Contains(causes, ex => ex is SqliteException);
            Assert.Contains(causes, ex => ex is EdgeIngestionException { Code: EdgeErrorCode.IngestionMetadataInvalid });
        }
        else
        {
            Assert.IsType<SqliteException>(error.InnerException);
        }

        Assert.Equal("red", await ReadTenantAsync(host.Database));
    }

    [Fact]
    public async Task Locked_database_reports_failed_revocation_and_retains_the_original_error()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields, o => o.BusyTimeout = TimeSpan.FromMilliseconds(100));
        using var collection = OpenMetadataCollection(host, fields);
        using var seed = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await seed.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        using var wrapper = new ServiceOverrideCollection(collection) { Database = new ShortTimeoutDatabase(host.Database) };
        using var writer = new EdgeVectorStoreMediWriter(wrapper, host.Generator, "medi") { MetadataFields = fields };
        var locker = await host.Database.OpenConnectionAsync(Token);
        await using (locker.ConfigureAwait(false))
        {
            await locker.ExecuteAsync("BEGIN IMMEDIATE", cancellationToken: Token);
            try
            {
                var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
                    writer.WriteAsync(new[] { TenantChunk("doc", null) }.ToAsyncEnumerable(), Token));
                Assert.Equal(EdgeErrorCode.IngestionCheckpointWriteFailed, error.Code);
                var causes = Assert.IsType<AggregateException>(error.InnerException).InnerExceptions;
                Assert.Contains(causes, ex => ex is SqliteException { SqliteErrorCode: 5 });
                Assert.Contains(causes, ex => ex is EdgeIngestionException { Code: EdgeErrorCode.IngestionMetadataInvalid });
                Assert.Equal("red", await ReadTenantAsync(host.Database));
            }
            finally
            {
                await locker.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task Invalid_access_removes_the_document_even_if_cancellation_starts_during_validation()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red"), TenantChunk("other", "blue") }.ToAsyncEnumerable(), Token);
        using var otherWriter = new EdgeVectorStoreMediWriter(collection, host.Generator, "other-source") { MetadataFields = fields };
        await otherWriter.WriteAsync(new[] { TenantChunk("doc", "blue") }.ToAsyncEnumerable(), Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var invalid = TenantChunk("doc", null);
        invalid.Metadata["tenant"] = new CancelOnString(stop);

        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(new[] { invalid }.ToAsyncEnumerable(), stop.Token));
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, error.Code);
        Assert.Equal("other-source", Assert.Single(await ReadRowsAsync(host.Database, "doc")).SourceId);
        Assert.Single(await ReadRowsAsync(host.Database, "other"));
    }

    [Fact]
    public async Task Successful_rewrite_removes_stale_chunks_beyond_sqlites_parameter_limit()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);

        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            var option = await connection.ScalarAsync<string>(
                "SELECT compile_options FROM pragma_compile_options() WHERE compile_options LIKE 'MAX_VARIABLE_NUMBER=%'",
                cancellationToken: Token);
            var limit = option is null ? 32766 : int.Parse(option["MAX_VARIABLE_NUMBER=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            var columns = await connection.QueryAsync(
                "SELECT name FROM pragma_table_info('chunks') WHERE name NOT IN ('_rowid', 'key')",
                reader => reader.GetString(0),
                cancellationToken: Token);
            var names = string.Join(", ", columns.Select(c => "\"" + c.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
            await connection.ExecuteAsync(
                $"""
                 WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < $count)
                 INSERT INTO chunks ("key", {names})
                 SELECT 'bulk-' || i, {names} FROM n CROSS JOIN chunks
                 WHERE source_id = 'medi' AND document_id = 'doc' AND "key" NOT LIKE 'bulk-%'
                 """,
                [new SqliteParameter("$count", limit + 1)],
                Token);
        }

        await writer.WriteAsync(new[] { TenantChunk("doc", "red") }.ToAsyncEnumerable(), Token);
        Assert.Single(await ReadRowsAsync(host.Database, "doc"));
        Assert.Equal("red", await ReadTenantAsync(host.Database));
    }

    [Fact]
    public async Task Invalid_access_removes_a_document_larger_than_sqlites_parameter_limit()
    {
        IngestionMetadataField[] fields = [new("tenant", IngestionMetadataKind.Access)];
        using var host = await StartMetadataHostAsync(fields);
        using var collection = OpenMetadataCollection(host, fields);
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        await writer.WriteAsync(new[] { TenantChunk("doc", "red"), TenantChunk("other", "blue") }.ToAsyncEnumerable(), Token);

        var connection = await host.Database.OpenConnectionAsync(Token);
        await using (connection.ConfigureAwait(false))
        {
            var option = await connection.ScalarAsync<string>(
                "SELECT compile_options FROM pragma_compile_options() WHERE compile_options LIKE 'MAX_VARIABLE_NUMBER=%'",
                cancellationToken: Token);
            var limit = option is null ? 32766 : int.Parse(option["MAX_VARIABLE_NUMBER=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            var columns = await connection.QueryAsync(
                "SELECT name FROM pragma_table_info('chunks') WHERE name NOT IN ('_rowid', 'key')",
                reader => reader.GetString(0),
                cancellationToken: Token);
            var names = string.Join(", ", columns.Select(c => "\"" + c.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
            await connection.ExecuteAsync(
                $"""
                 WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < $count)
                 INSERT INTO chunks ("key", {names})
                 SELECT 'bulk-' || i, {names} FROM n CROSS JOIN chunks
                 WHERE source_id = 'medi' AND document_id = 'doc' AND "key" NOT LIKE 'bulk-%'
                 """,
                [new SqliteParameter("$count", limit)],
                Token);
        }

        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() =>
            writer.WriteAsync(new[] { TenantChunk("doc", null) }.ToAsyncEnumerable(), Token));
        Assert.Equal(EdgeErrorCode.IngestionMetadataInvalid, error.Code);
        Assert.Empty(await ReadRowsAsync(host.Database, "doc"));
        Assert.Single(await ReadRowsAsync(host.Database, "other"));
    }

    private sealed class CancelOnString(CancellationTokenSource source)
    {
        public override string ToString()
        {
            source.Cancel();
            return string.Empty;
        }
    }

    private static Task<MediTestHost> StartMetadataHostAsync(
        IReadOnlyList<IngestionMetadataField> fields,
        Action<SqliteOptions>? configureSqlite = null,
        Action<EdgeBuilder>? configureEdge = null) =>
        MediTestHost.StartAsync(o =>
        {
            foreach (var field in fields)
            {
                o.MetadataFields.Add(field);
            }

            o.MetadataMigrationVersion = 3;
        }, configureSqlite, configureEdge);

    private static Microsoft.Extensions.VectorData.VectorStoreCollection<object, Dictionary<string, object?>>
        OpenMetadataCollection(
            MediTestHost host, IReadOnlyList<IngestionMetadataField> fields, string name = "chunks") =>
        host.Store.GetDynamicCollection(name, IngestionSchema.BuildDefinition(
            384, Microsoft.Extensions.VectorData.DistanceFunction.CosineDistance, fullTextIndexed: true, fields));

    /// <summary>The message of a write refused with 6011 before it read a chunk.</summary>
    private static async Task<string> RefusedKindAsync(
        MediTestHost host,
        Microsoft.Extensions.VectorData.VectorStoreCollection<object, Dictionary<string, object?>> collection,
        IReadOnlyList<IngestionMetadataField> fields)
    {
        using var writer = new EdgeVectorStoreMediWriter(collection, host.Generator, "medi") { MetadataFields = fields };
        var calls = host.Generator.CallCount;
        var read = false;
        var error = await Assert.ThrowsAsync<EdgeConfigurationException>(() => writer.WriteAsync(Chunks(), Token))
            .ConfigureAwait(false);
        Assert.Equal(EdgeErrorCode.IngestionCollectionSchemaMismatch, error.Code);
        Assert.False(read);
        Assert.Equal(calls, host.Generator.CallCount);
        return error.Message;

        async IAsyncEnumerable<IngestionChunk<string>> Chunks()
        {
            read = true;
            yield return TenantChunk("doc", "green");
            await Task.Yield();
        }
    }

    private static IngestionChunk<string> TenantChunk(string documentId, string? tenant)
    {
        var chunk = new IngestionChunk<string>("text", new IngestionDocument(documentId), null);
        if (tenant is not null)
        {
            chunk.Metadata["tenant"] = tenant;
        }

        return chunk;
    }

    private static async Task<string?> ReadTenantAsync(IEdgeDatabase database)
    {
        var connection = await database.OpenConnectionAsync(Token).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await connection.ScalarAsync<string>("SELECT tenant FROM chunks", cancellationToken: Token).ConfigureAwait(false);
        }
    }

    private static async Task<FileInfo> WriteFileAsync(MediTestHost host, string name, string content)
    {
        var directory = Path.Combine(host.Root, "docs");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        await File.WriteAllTextAsync(path, content, Token).ConfigureAwait(false);
        return new FileInfo(path);
    }

    internal static async Task<IReadOnlyList<IngestedChunk>> ReadRowsAsync(IEdgeDatabase database, string documentId)
    {
        var connection = await database.OpenConnectionAsync(Token).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await connection.QueryAsync(
                """
                SELECT "key","source_id","document_id","ordinal","text","heading_path","char_start","char_end",
                       "token_count","page","block_kind","extractor_id","media_type","content_hash"
                FROM "chunks" WHERE "document_id" = $d ORDER BY "ordinal"
                """,
                reader => new IngestedChunk(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) || reader.GetString(5).Length == 0 ? null : reader.GetString(5),
                    reader.GetInt32(6),
                    reader.GetInt32(7),
                    reader.GetInt32(8),
                    reader.GetInt32(9),
                    reader.GetString(10),
                    reader.GetString(11),
                    reader.GetString(12),
                    ContentHash.FromBlob((byte[])reader.GetValue(13)),
                    DateTimeOffset.MinValue),
                [new SqliteParameter("$d", documentId)],
                Token).ConfigureAwait(false);
        }
    }

    /// <summary>A collection that answers no GetService request - i.e. not one of SP2's.</summary>
    private class ForeignCollection : Microsoft.Extensions.VectorData.VectorStoreCollection<object, Dictionary<string, object?>>
    {
        public override string Name => "foreign";

        public override Task<bool> CollectionExistsAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

        public override Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task EnsureCollectionDeletedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task<Dictionary<string, object?>?> GetAsync(
            object key, Microsoft.Extensions.VectorData.RecordRetrievalOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<Dictionary<string, object?>?>(null);

        public override IAsyncEnumerable<Dictionary<string, object?>> GetAsync(
            System.Linq.Expressions.Expression<Func<Dictionary<string, object?>, bool>> filter,
            int top,
            Microsoft.Extensions.VectorData.FilteredRecordRetrievalOptions<Dictionary<string, object?>>? options = null,
            CancellationToken cancellationToken = default) => AsyncEnumerable.Empty<Dictionary<string, object?>>();

        public override Task DeleteAsync(object key, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task UpsertAsync(Dictionary<string, object?> record, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task UpsertAsync(IEnumerable<Dictionary<string, object?>> records, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override IAsyncEnumerable<Microsoft.Extensions.VectorData.VectorSearchResult<Dictionary<string, object?>>> SearchAsync<TInput>(
            TInput searchValue,
            int top,
            Microsoft.Extensions.VectorData.VectorSearchOptions<Dictionary<string, object?>>? options = null,
            CancellationToken cancellationToken = default) =>
            AsyncEnumerable.Empty<Microsoft.Extensions.VectorData.VectorSearchResult<Dictionary<string, object?>>>();

        public override object? GetService(Type serviceType, object? serviceKey = null) => null;
    }

    private sealed class ServiceOverrideCollection(
        Microsoft.Extensions.VectorData.VectorStoreCollection<object, Dictionary<string, object?>> inner)
        : ForeignCollection
    {
        public bool HideModel { get; init; }

        public IEdgeDatabase? Database { get; init; }

        public override string Name => inner.Name;

        public override Task UpsertAsync(IEnumerable<Dictionary<string, object?>> records, CancellationToken cancellationToken = default) =>
            inner.UpsertAsync(records, cancellationToken);

        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(IEdgeDatabase) && Database is not null ? Database
            : HideModel && serviceType.FullName == "Microsoft.Extensions.VectorData.ProviderServices.CollectionModel"
                ? null : inner.GetService(serviceType, serviceKey);
    }

    private sealed class ShortTimeoutDatabase(IEdgeDatabase inner) : IEdgeDatabase
    {
        public string Name => inner.Name;

        public string Path => inner.Path;

        public bool IsEncrypted => inner.IsEncrypted;

        public ValueTask<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
            inner.OpenConnectionAsync(cancellationToken);

        public async Task<T> ExecuteInTransactionAsync<T>(
            Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> work,
            CancellationToken cancellationToken = default)
        {
            var connection = await inner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                connection.DefaultTimeout = 1;
                var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var result = await work(connection, transaction, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
            }
        }

        public Task<SqliteDatabaseInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
            inner.GetInfoAsync(cancellationToken);

        public Task<SqliteCheckResult> CheckAsync(CancellationToken cancellationToken = default) =>
            inner.CheckAsync(cancellationToken);

        public Task RekeyAsync(SqliteKey newKey, CancellationToken cancellationToken = default) =>
            inner.RekeyAsync(newKey, cancellationToken);

        public Task CheckpointAsync(CancellationToken cancellationToken = default) =>
            inner.CheckpointAsync(cancellationToken);
    }
}
