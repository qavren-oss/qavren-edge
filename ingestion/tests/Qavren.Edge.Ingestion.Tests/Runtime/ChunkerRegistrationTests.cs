using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Sqlite;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Runtime;

public sealed class ChunkerRegistrationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Default_recipes_retain_their_exact_hashes()
    {
        using var host = await IngestionTestHost.StartAsync();
        var recipe = await host.Pipeline.GetRecipeAsync(Token);
        Assert.Equal("3df72fece1140c03c79f6e22b1aa941c", recipe.Hash);
        Assert.Equal("17dfedf9018fc5eaf077134ebfafc39d", RecipeComposition.WithExtractor(recipe, "text:1").Hash);
        Assert.Equal("bc3ecf0e997b544e828b587dec7988de", RecipeComposition.WithExtractor(recipe, "markdown:1").Hash);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Edited_heading_repairs_display_without_embedding_again(bool repairOrdinals)
    {
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            o.Chunking.PrependHeadingPath = false;
            o.RepairOrdinals = repairOrdinals;
        });
        var source = new RecordingSource().Add("a.md", "# One\n\nbody", IngestionMediaTypes.Markdown);
        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        var result = await host.Pipeline.RunAsync(source.Replace("a.md", "# Two\n\nbody"), cancellationToken: Token);
        Assert.Equal(1, result.DocumentsIndexed);
        Assert.Equal(0, result.EmbedCalls);
        Assert.Equal(1, result.ChunksRepaired);
        var table = host.Services.GetRequiredService<IngestionRegistry>().Resolve(null).DataTable;
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using var lease = connection.ConfigureAwait(false);
        var headings = await connection.QueryAsync($"SELECT \"{IngestionColumns.HeadingPath}\" FROM \"{table}\"",
            reader => reader.GetString(0), cancellationToken: Token);
        Assert.Equal("Two", Assert.Single(headings));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_selected_route_invalidates_the_document(bool timestamp)
    {
        using var first = await IngestionTestHost.StartAsync();
        var root = first.Services.GetRequiredService<IEdgePaths>().Data;
        var source = new RecordingSource().Add("a.txt", "alpha").Add("b.md", "beta", IngestionMediaTypes.Markdown);
        await first.Pipeline.RunAsync(source, cancellationToken: Token);

        Task<IngestionTestHost> Open(int version, bool strict = false) => IngestionTestHost.StartAsync(
            o =>
            {
                o.StrictRecipe = strict;
                o.SkipUnchangedByTimestamp = timestamp;
            },
            configure: edge => edge.AddChunker(new Plugin("chosen", version), ["TEXT/PLAIN"], 2)
                .AddChunker(new Plugin("unused", 1), ["text/plain"], 1),
            root: root);

        using var second = await Open(1);
        Assert.Equal(1, (await second.Pipeline.GetStatusAsync(ct: Token)).RecipeStaleCount);
        var changed = await second.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(1, changed.DocumentsIndexed);
        Assert.Equal(1, changed.DocumentsSkipped);
        Assert.Equal("chosen alpha", Assert.Single(Assert.Single(second.Generator.Calls)));

        using var unrelated = await IngestionTestHost.StartAsync(
            configure: edge => edge.AddChunker(new Plugin("chosen", 1), ["text/plain"], 2)
                .AddChunker(new Plugin("unused", 2), ["text/plain"], 1),
            root: root);
        Assert.Equal(2, (await unrelated.Pipeline.RunAsync(source, cancellationToken: Token)).DocumentsSkipped);

        using var strict = await Open(2, true);
        var error = await Assert.ThrowsAsync<EdgeIngestionException>(() => strict.Pipeline.RunAsync(source, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.IngestionRecipeChanged, error.Code);
        Assert.Empty(strict.Generator.Calls);
        Assert.Equal(2, (await second.Pipeline.RunAsync(source, cancellationToken: Token)).DocumentsSkipped);

        using var third = await Open(2);
        var run = await third.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(1, run.EmbedCalls);
        Assert.Equal(1, run.DocumentsSkipped);
        var status = await third.Pipeline.GetStatusAsync(ct: Token);
        Assert.Equal(0, status.RecipeStaleCount);
        Assert.Equal(2, status.ChunkCount);
        var table = third.Services.GetRequiredService<IngestionRegistry>().Resolve(null).VectorTable;
        var connection = await third.Database.OpenConnectionAsync(Token);
        await using var lease = connection.ConfigureAwait(false);
        Assert.Equal(2, await connection.ScalarAsync<long>($"SELECT COUNT(*) FROM \"{table}\"", cancellationToken: Token));
    }

    [Theory]
    [InlineData("plain", 1)]
    [InlineData("auto", 1)]
    [InlineData("plugin", 0)]
    [InlineData("", 1)]
    [InlineData("first", 1)]
    [InlineData("tie", 1)]
    public void Rejects_reserved_duplicate_ambiguous_and_invalid_ids(string id, int version)
    {
        using var provider = IngestionTestHost.Build(edge => edge.AddIngestion(1)
            .AddChunker(new Plugin("first", 1), ["text/plain"])
            .AddChunker(new Plugin(id, version), id == "tie" ? ["TEXT/PLAIN"] : []));
        var error = Assert.Throws<EdgeConfigurationException>(() => provider.GetRequiredService<ChunkerRegistry>());
        Assert.Equal(EdgeErrorCode.IngestionOptionsInvalid, error.Code);
    }

    [Fact]
    public async Task Custom_display_edits_repair_the_text_without_changing_the_vector()
    {
        using var host = await IngestionTestHost.StartAsync(o => o.ChunkerId = "stable",
            configure: edge => edge.AddChunker(new Plugin("stable", 1)));
        var source = new RecordingSource().Add("a.txt", "alpha");
        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        var result = await host.Pipeline.RunAsync(source.Replace("a.txt", "bravo"), cancellationToken: Token);
        Assert.Equal(0, result.EmbedCalls);
        Assert.Equal(1, result.ChunksRepaired);
        var table = host.Services.GetRequiredService<IngestionRegistry>().Resolve(null).DataTable;
        var connection = await host.Database.OpenConnectionAsync(Token);
        await using var lease = connection.ConfigureAwait(false);
        var texts = await connection.QueryAsync($"SELECT \"{IngestionColumns.Text}\" FROM \"{table}\"",
            reader => reader.GetString(0), cancellationToken: Token);
        Assert.Equal("bravo", Assert.Single(texts));
    }

    [Theory]
    [InlineData("offset")]
    [InlineData("ordinal")]
    [InlineData("count")]
    [InlineData("empty")]
    [InlineData("budget")]
    public async Task Rejects_bad_second_draft_before_the_first_write(string fault)
    {
        using var host = await IngestionTestHost.StartAsync(o => o.ChunkerId = "plugin",
            configureBeforeIngestion: edge => edge.AddChunker(new Plugin("plugin", 1, fault)));
        var result = await host.Pipeline.RunAsync(new RecordingSource().Add("a.txt", "alpha"), cancellationToken: Token);
        Assert.Equal(1, result.DocumentsFailed);
        Assert.Empty(host.Generator.Calls);
        Assert.Equal(0, (await host.Pipeline.GetStatusAsync(ct: Token)).ChunkCount);
    }

    private sealed class Plugin(string id, int version, string? fault = null) : IChunker
    {
        public string Id => id;
        public int Version => version;

        public IEnumerable<ChunkDraft> Chunk(ExtractedDocument document, ResolvedChunkOptions options, IChunkTokenizer tokenizer)
        {
            var valid = new ChunkDraft(0, document.Text, Id == "stable" ? Id : Id + " " + document.Text, [], null,
                0, document.Text.Length, tokenizer.CountTokens(document.Text), DocumentBlockKind.Paragraph, -1);
            yield return valid;
            if (fault is not null)
            {
                var next = valid with { Ordinal = 1 };
                yield return fault switch
                {
                    "offset" => next with { CharEnd = document.Text.Length + 1 },
                    "ordinal" => valid,
                    "count" => next with { TokenCount = 500 },
                    "empty" => next with { EmbedText = " " },
                    _ => next with { EmbedText = string.Concat(Enumerable.Repeat("a ", 300)) },
                };
            }
        }
    }
}
