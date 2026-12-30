using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Qavren.Edge.Rag.Tests.Fakes;
using Xunit;

namespace Qavren.Edge.Rag.Tests;

/// <summary>
/// Spec 14.4, plan adjustment 27. "Prompt and completion text are logged at <c>Trace</c> only and
/// never above" is a privacy contract, because a RAG prompt contains the user's private corpus.
/// This is the assertion, not the convention.
/// </summary>
public class LoggingPrivacyTests
{
    [Fact]
    public async Task Malformed_scope_cannot_reach_a_legacy_retriever_or_chat_client()
    {
        using var inner = new FakeChatClient("ungrounded");
        var retriever = new FakeRetriever(Corpus());
        using var client = new RagChatClient(inner, retriever);
        var options = new ChatOptions { AdditionalProperties = new() { ["qavren.edge.rag.scope"] = "private-source" } };
        await Assert.ThrowsAsync<EdgeRagException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, Question)], options, TestContext.Current.CancellationToken));
        Assert.Equal(0, retriever.CallCount);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public void Scope_snapshots_deduplicates_and_bounds_each_list()
    {
        string[] ids = ["A", "A", "a"];
        var scope = new RetrievalScope(ids, [new("A", "doc"), new("A", "doc")]);
        ids[0] = "other";
        Assert.Equal(["A", "a"], scope.SourceIds);
        Assert.Single(scope.Documents!);
        Assert.True(new RetrievalScope().IsEmpty);
        Assert.True(new RetrievalScope(["a"], []).IsEmpty);
        Assert.True(new RetrievalScope(["a"], [new("b", "doc")]).IsEmpty);
        Assert.Throws<EdgeRagException>(() => new RetrievalScope([" "]));
        Assert.Throws<EdgeRagException>(() => new RetrievalScope(documents: [new("a", "x\0y")]));
        Assert.Throws<EdgeRagException>(() => new RetrievalScope(Enumerable.Repeat("a", 129)));
        Assert.Throws<EdgeRagException>(() => new RetrievalScope(documents: Enumerable.Repeat(new ScopedDocument("a", "b"), 129)));
    }

    [Fact]
    public void Scope_rejects_ids_that_would_change_when_encoded_as_utf8()
    {
        Assert.Throws<EdgeRagException>(() => new RetrievalScope(["area-\uD800"]));
        Assert.Throws<EdgeRagException>(() => new RetrievalScope(documents: [new("a\uDC00b", "doc")]));
        Assert.Throws<EdgeRagException>(() => new RetrievalScope(documents: [new("area", "doc\uD800x")]));

        var pair = new ScopedDocument("area-\uFFFD", "doc-\U0001F4C4");
        Assert.Equal(pair, Assert.Single(new RetrievalScope([pair.SourceId], [pair]).Documents!));
    }

    [Fact]
    public async Task Required_and_unsupported_scopes_fail_before_passthrough()
    {
        using var inner = new FakeChatClient("ungrounded");
        using var client = new RagChatClient(inner, new FakeRetriever(Corpus()),
            new() { RequireScope = true, ShouldRetrieve = (_, _) => false });
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<EdgeRagException>(() => client.GetResponseAsync(Question, cancellationToken: token));
        var options = new ChatOptions().SetRetrievalScope(new(["private"]));
        await Assert.ThrowsAsync<EdgeRagException>(() => client.GetResponseAsync(Question, options, token));
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task Scope_is_private_on_passthrough_empty_and_failed_turns()
    {
        using var logs = new RecordingLoggerFactory(LogLevel.Trace);
        using var inner = new FakeChatClient("passthrough");
        var collection = new FakeVectorCollection("notes", TestCorpus.Rows());
        var retriever = new VectorStoreRetriever<string, TestRecord>(collection, r => new(r.Key, r.Text),
            o => o.ScopeFilter = scope => throw new InvalidOperationException(scope.SourceIds![0]));
        var settings = new RagOptions { ShouldRetrieve = (_, _) => false, ContinueOnRetrievalFailure = true };
        using var client = new RagChatClient(inner, retriever, settings, logs);
        var token = TestContext.Current.CancellationToken;
        var options = new ChatOptions().SetRetrievalScope(new(["private"]));
        options.AdditionalProperties![RagCitations.SourcesPropertyKey] = Corpus();
        await client.GetResponseAsync(Question, options, token);
        Assert.Empty(inner.LastSources);
        Assert.True(options.AdditionalProperties.ContainsKey(RagCitations.SourcesPropertyKey));
        Assert.False(inner.LastOptions!.AdditionalProperties!.ContainsKey(RetrievalScope.PropertyKey));
        Assert.True(options.AdditionalProperties!.ContainsKey(RetrievalScope.PropertyKey));
        settings.ShouldRetrieve = null;
        var error = await Assert.ThrowsAsync<EdgeRagException>(() => client.GetResponseAsync(Question, options, token));
        Assert.DoesNotContain("private", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Records, r => r.Message.Contains("private", StringComparison.Ordinal));
        await client.GetResponseAsync(Question, options.SetRetrievalScope(new([])), token);
        Assert.Null(collection.LastLane);
        Assert.Equal(1, inner.CallCount);
    }

    private const string Question = "QUESTIONMARKERZZZ";
    private const string Chunk = "CHUNKMARKERZZZ retrieved body";
    private const string Answer = "ANSWERMARKERZZZ [1].";

    private static readonly string[] Private = [Question, Chunk, "ANSWERMARKERZZZ"];

    private static IReadOnlyList<RagSource> Corpus() =>
        [new RagSource("chunk-private", Chunk) { Title = "Private", ScoreKind = RetrievalScoreKind.Distance }];

    private static async Task DriveAsync(IChatClient client, ILoggerFactory factory)
    {
        _ = factory;
        await client
            .GetResponseAsync(
                [new ChatMessage(ChatRole.User, Question)],
                cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task AtTraceThePrivateStringsAppearOnlyInTraceRecords()
    {
        using var factory = new RecordingLoggerFactory(LogLevel.Trace);
        using var inner = new FakeChatClient(Answer);
        using var client = new RagChatClient(inner, new FakeRetriever(Corpus()), null, factory);

        await DriveAsync(client, factory).ConfigureAwait(true);

        var carrying = factory.Records
            .Where(r => Private.Any(p => r.Message.Contains(p, StringComparison.Ordinal)))
            .ToList();

        Assert.NotEmpty(carrying);
        Assert.All(carrying, record => Assert.Equal(LogLevel.Trace, record.Level));
    }

    [Fact]
    public async Task AtDebugNoneOfThePrivateStringsAppearsInAnyRecordAndTheTurnStillLogsItsCounts()
    {
        using var factory = new RecordingLoggerFactory(LogLevel.Debug);
        using var inner = new FakeChatClient(Answer);
        using var client = new RagChatClient(inner, new FakeRetriever(Corpus()), null, factory);

        await DriveAsync(client, factory).ConfigureAwait(true);

        Assert.DoesNotContain(
            factory.Records,
            record => Private.Any(p => record.Message.Contains(p, StringComparison.Ordinal)));

        Assert.Contains(factory.Records, r => r.EventId.Id == EdgeRagEventIds.Retrieved);
        Assert.Contains(factory.Records, r => r.EventId.Id == EdgeRagEventIds.ContextAssembled);
        Assert.Contains(factory.Records, r => r.EventId.Id == EdgeRagEventIds.CitationsAttached);
    }

    [Fact]
    public async Task TheExtractiveFloorObeysTheSameRuleAtTrace()
    {
        using var factory = new RecordingLoggerFactory(LogLevel.Trace);
        using var floor = new ExtractiveChatClient(null, factory);
        using var client = new RagChatClient(floor, new FakeRetriever(Corpus()), null, factory);

        await DriveAsync(client, factory).ConfigureAwait(true);

        var carrying = factory.Records
            .Where(r => r.Message.Contains(Chunk, StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(carrying);
        Assert.All(carrying, record => Assert.Equal(LogLevel.Trace, record.Level));
    }

    [Fact]
    public async Task TheExtractiveFloorLeaksNothingAtDebugEvenThoughItsAnswerIsTheCorpus()
    {
        using var factory = new RecordingLoggerFactory(LogLevel.Debug);
        using var floor = new ExtractiveChatClient(null, factory);
        using var client = new RagChatClient(floor, new FakeRetriever(Corpus()), null, factory);

        await DriveAsync(client, factory).ConfigureAwait(true);

        Assert.DoesNotContain(
            factory.Records,
            record => record.Message.Contains(Chunk, StringComparison.Ordinal));

        Assert.Contains(factory.Records, r => r.EventId.Id == EdgeRagEventIds.ExtractiveAnswer);
    }
}
