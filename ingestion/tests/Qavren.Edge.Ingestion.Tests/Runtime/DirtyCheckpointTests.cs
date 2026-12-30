using Qavren.Edge.Sqlite;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Runtime;

/// <summary>
/// A pass that starts changing a document's chunks marks the checkpoint an earlier pass left, so
/// nothing vouches for the chunks again until a pass finishes.
/// </summary>
public sealed class DirtyCheckpointTests
{
    private const string NothingReadsThis = "application/x-nothing-reads-this";

    private static readonly string s_long = string.Concat(Enumerable.Repeat("blue content ", 1000));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bytes_restored_after_a_stopped_replacement_are_not_skipped(bool byTimestamp)
    {
        using var host = await IngestionTestHost.StartAsync(o => o.SkipUnchangedByTimestamp = byTimestamp);
        var source = new RecordingSource().Add("note", "alpha");
        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        await StopInsideAsync(host, source.Replace("note", s_long));

        var stopped = await host.Pipeline.GetStatusAsync(ct: Token);
        var restored = await host.Pipeline.RunAsync(source.Replace("note", "alpha"), cancellationToken: Token);

        Assert.Equal(1, restored.DocumentsIndexed);
        Assert.Equal(0, restored.EmbedCalls);
        Assert.Equal(1, await ChunksAsync(host));
        Assert.Equal(1, (await host.Pipeline.RunAsync(source, cancellationToken: Token)).DocumentsSkipped);

        // In between, the status did not claim the document was indexed.
        Assert.Equal(0, stopped.IndexedCount);
        Assert.Equal(1, stopped.StaleDocumentCount);
    }

    [Fact]
    public async Task A_failure_recorded_over_a_stopped_replacement_does_not_vouch_for_its_chunks()
    {
        using var host = await IngestionTestHost.StartAsync(o => o.MaxDocumentBytes = 100_000);
        var source = new RecordingSource().Add("note", "alpha");
        await host.Pipeline.RunAsync(source, cancellationToken: Token);
        await StopInsideAsync(host, source.Replace("note", s_long));
        Assert.Single((await host.Pipeline.RunAsync(
            source.Replace("note", new string('x', 100_001)), cancellationToken: Token)).Failures);

        // The first run's bytes again, with nothing to extract them: its chunks may be kept only
        // while they are the only ones there.
        await host.Pipeline.RunAsync(
            source.Remove("note").Add("note", "alpha", NothingReadsThis), cancellationToken: Token);

        Assert.Equal(0, await ChunksAsync(host));
    }

    [Theory]
    [InlineData("NoTextLayer", false)]
    [InlineData("Unsupported", false)]
    [InlineData("NoTextLayer", true)]
    public async Task Chunks_removed_before_their_checkpoint_was_written_come_back_with_the_old_bytes(
        string status, bool thenOversized)
    {
        using var host = await IngestionTestHost.StartAsync(o => o.MaxDocumentBytes = 100);
        var source = new RecordingSource().Add("note", "alpha");
        await host.Pipeline.RunAsync(source, cancellationToken: Token);

        // The process going away between the chunk delete and the checkpoint.
        await ExecuteAsync(
            host,
            $"""
             CREATE TRIGGER "refuse_checkpoint" BEFORE UPDATE ON "qedge_ingest_document" WHEN NEW."status" = '{status}'
             BEGIN SELECT RAISE(ABORT, 'refused'); END
             """);
        source.Remove("note");
        var stopped = await host.Pipeline.RunAsync(
            status == "NoTextLayer" ? source.Add("note", string.Empty) : source.Add("note", "beta", NothingReadsThis),
            cancellationToken: Token);
        Assert.Equal(IngestionRunOutcome.Failed, stopped.Outcome);
        Assert.Equal(0, await ChunksAsync(host));
        await ExecuteAsync(host, """DROP TRIGGER "refuse_checkpoint" """);

        // A verdict in between that never opens the file has no hash of its own to record.
        if (thenOversized)
        {
            Assert.Single((await host.Pipeline.RunAsync(
                source.Replace("note", new string('x', 101)), cancellationToken: Token)).Failures);
        }

        await host.Pipeline.RunAsync(source.Remove("note").Add("note", "alpha"), cancellationToken: Token);

        Assert.Equal(1, await ChunksAsync(host));
    }

    private static async Task StopInsideAsync(IngestionTestHost host, IngestionSource source)
    {
        var stopped = await host.Pipeline.RunAsync(
            source,
            options: new IngestionRunOptions { WriteBatchSize = 1, Budget = new IngestionBudget { MaxChunks = 1 } },
            cancellationToken: Token).ConfigureAwait(true);
        Assert.Equal(IngestionRunOutcome.Suspended, stopped.Outcome);
        Assert.Equal(1, stopped.ChunksAdded);
    }

    private static async Task<long> ChunksAsync(IngestionTestHost host) =>
        (await host.Pipeline.GetStatusAsync(ct: Token).ConfigureAwait(true)).ChunkCount;

    private static async Task ExecuteAsync(IngestionTestHost host, string sql)
    {
        var connection = await host.Database.OpenConnectionAsync(Token).ConfigureAwait(true);
        await using (connection.ConfigureAwait(true))
        {
            await connection.ExecuteAsync(sql, parameters: null, Token).ConfigureAwait(true);
        }
    }
}
