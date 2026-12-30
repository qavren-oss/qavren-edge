using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qavren.Edge.Ingestion.Tests.Runtime;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Chunking;

public sealed class CsvTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FakeChunkTokenizer Tokenizer = new();

    private static ValueTask<ExtractedDocument> Read(string text, bool header = true, int field = 256, int rows = 100) =>
        new CsvExtractor(header, field, rows).ExtractAsync(
            new("table.csv", IngestionMediaTypes.Csv, _ => ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text)))),
            new("test", "chunks", 65536, new(), NullLogger.Instance), Token);

    private static ChunkDraft[] Pack(ExtractedDocument document, int max = 6, bool repeat = true,
        ChunkOverflow overflow = ChunkOverflow.Split)
    {
        var options = new ChunkOptions
        {
            MaxTokens = max,
            OverlapTokens = 0,
            MinTokens = 1,
            RepeatTableHeaderRow = repeat,
            Overflow = overflow,
        }.Resolve(ChunkModelProfile.MiniLmL6V2Int8, Tokenizer);
        return [.. new CsvRecordChunker().Chunk(document, options, Tokenizer)];
    }

    [Fact]
    public async Task Golden_multiline_quotes_commas_trailing_empty_fields_and_offsets()
    {
        const string header = "part, description,";
        const string first = "A,\"blue, \"\"large\"\"\nitem\",";
        const string second = "B, green,";
        var doc = await Read("\uFEFF" + header + "\r\n" + first.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n" + second);
        Assert.Equal([header, first, second], doc.Blocks.Select(b => doc.Text[b.Start..b.End]));
        Assert.All(doc.Blocks, b => Assert.Equal(DocumentBlockKind.TableRow, b.Kind));
        var chunks = Pack(doc);
        Assert.Equal([header + "\n" + first, header + "\n" + second], chunks.Select(d => d.Text));
        Assert.Equal([first, second], chunks.Select(d => doc.Text[d.CharStart..d.CharEnd]));
        Assert.Equal([5, 4], chunks.Select(d => d.TokenCount));
        Assert.All(chunks, d => Assert.Equal(d.Text, d.EmbedText));
        Assert.Equal(doc.Text, Assert.Single(Pack(doc, 10, repeat: false)).Text);
    }

    [Fact]
    public async Task Generated_records_round_trip_in_order_without_splitting_or_losing_offsets()
    {
        var random = new Random(7183);
        string[] cells = ["x", "ex ample", "漢字", "a,b", "a\nb", "\"", "", "🍀"];
        for (var trial = 0; trial < 100; trial++)
        {
            var records = Enumerable.Range(0, random.Next(1, 50)).Select(n =>
                $"{n},\"{cells[random.Next(cells.Length)].Replace("\"", "\"\"", StringComparison.Ordinal)}\",").ToArray();
            var doc = await Read(string.Join('\n', records), header: false);
            var max = random.Next(3, 14);
            var chunks = Pack(doc, max);
            Assert.Equivalent(chunks, Pack(doc, max), strict: true);
            Assert.Equal(doc.Text, string.Join('\n', chunks.Select(d => d.Text)));
            Assert.Equal(records, doc.Blocks.Select(b => doc.Text[b.Start..b.End]));
            Assert.Equal(Enumerable.Range(0, chunks.Length), chunks.Select(d => d.Ordinal));
            Assert.All(chunks, chunk =>
            {
                Assert.InRange(chunk.TokenCount, 1, max);
                Assert.Equal(chunk.Text, doc.Text[chunk.CharStart..chunk.CharEnd]);
                Assert.Contains(doc.Blocks, b => b.Start == chunk.CharStart);
                Assert.Contains(doc.Blocks, b => b.End == chunk.CharEnd);
            });
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r\n")]
    [InlineData("header,only\n")]
    public async Task No_data_produces_no_passages(string input) => Assert.Empty(Pack(await Read(input)));

    [Theory]
    [InlineData("private\"cell")]
    [InlineData("\"private")]
    [InlineData("\"private\"extra")]
    [InlineData("private,\"a\"\"")]
    public async Task Malformed_quoting_does_not_disclose_values(string input)
    {
        var error = await Assert.ThrowsAsync<EdgeExtractionException>(() => Read(input).AsTask());
        Assert.Equal(EdgeErrorCode.DocumentMalformed, error.Code);
        Assert.DoesNotContain("private", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Field_and_record_limits_are_enforced()
    {
        var field = await Assert.ThrowsAsync<EdgeExtractionException>(() => Read("\"a,b\"", field: 4).AsTask());
        var rows = await Assert.ThrowsAsync<EdgeExtractionException>(() => Read("a,b\nc,d", rows: 1).AsTask());
        Assert.Equal(EdgeErrorCode.IngestionDocumentTooLarge, field.Code);
        Assert.Equal(field.Code, rows.Code);
    }

    [Theory]
    [InlineData(ChunkOverflow.Split)]
    [InlineData(ChunkOverflow.Throw)]
    [InlineData(ChunkOverflow.Truncate)]
    public async Task Oversized_records_or_headers_fail_intact(ChunkOverflow policy)
    {
        foreach (var text in new[] { "a b c d\n1", "a b\n\"1\n2\"", "a\n1 2 3 4" })
        {
            var doc = await Read(text);
            var error = Assert.Throws<EdgeChunkingException>(() => Pack(doc, 3, overflow: policy));
            Assert.Equal(EdgeErrorCode.ChunkContextTooLong, error.Code);
        }
    }

    [Fact]
    public async Task Overflow_on_refresh_keeps_previous_passage_stale_until_retry()
    {
        using var host = await IngestionTestHost.StartAsync(o =>
        {
            o.Chunking.MaxTokens = 4;
            o.Chunking.MinTokens = 1;
            o.Chunking.OverlapTokens = 0;
        }, configure: edge => edge.AddCsvExtractor(true));
        var source = new RecordingSource().Add("a.csv", "code, name\n1, tea");
        var first = await host.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(1, first.ChunksAdded);
        var failed = await host.Pipeline.RunAsync(source.Replace("a.csv", "code, name\n1, black tea"), cancellationToken: Token);
        Assert.Equal(1, failed.DocumentsFailed);
        Assert.Equal(0, failed.EmbedCalls);
        var status = await host.Pipeline.GetStatusAsync(ct: Token);
        Assert.Equal(1, status.ChunkCount);
        Assert.Equal(1, status.RecipeStaleCount);
        var retry = await host.Pipeline.RunAsync(source.Replace("a.csv", "code, name\n1, coffee"), cancellationToken: Token);
        Assert.Equal(1, retry.DocumentsIndexed);
        Assert.Equal(0, (await host.Pipeline.GetStatusAsync(ct: Token)).RecipeStaleCount);
    }

    [Fact]
    public async Task Csv_is_opt_in_and_header_policy_invalidates_both_skip_gates()
    {
        var source = new RecordingSource().Add("a.csv", "a,b\n1,2").Add("b", "a,b\n3,4", IngestionMediaTypes.Csv);
        using var first = await IngestionTestHost.StartAsync();
        var legacy = await first.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal("text", legacy.Documents[0].ExtractorId);
        var root = first.Services.GetRequiredService<IEdgePaths>().Data;
        Task<IngestionTestHost> Open(bool header) => IngestionTestHost.StartAsync(
            o => o.SkipUnchangedByTimestamp = true, configure: edge => edge.AddCsvExtractor(header), root: root);
        using var registered = await Open(true);
        var structured = await registered.Pipeline.RunAsync(source, cancellationToken: Token);
        Assert.Equal(2, structured.DocumentsIndexed);
        Assert.All(structured.Documents, d => Assert.Equal("csv", d.ExtractorId));
        Assert.Equal(2, (await registered.Pipeline.RunAsync(source, cancellationToken: Token)).DocumentsSkipped);
        using var changed = await Open(false);
        Assert.Equal(2, (await changed.Pipeline.RunAsync(source, cancellationToken: Token)).DocumentsIndexed);
        Assert.Equal(2, (await changed.Pipeline.GetStatusAsync(ct: Token)).ChunkCount);
    }
}
