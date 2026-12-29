using Microsoft.Extensions.AI;
using Qavren.Edge.Rag.Tests.Fakes;
using Xunit;

namespace Qavren.Edge.Rag.Tests;

public sealed class RagEvidenceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Paused_and_completed_turns_on_one_client_keep_separate_counts()
    {
        var retriever = new DelegateRetriever("test", (query, _, _) =>
            Task.FromResult<IEnumerable<RagSource>>(query == "first" ? TestCorpus.Two() : []));
        using var inner = new FakeChatClient("answer", " [2]");
        using var client = new RagChatClient(inner, retriever, new() { AttachEvidenceToResponse = true });
        await using var first = client.GetStreamingResponseAsync("first", cancellationToken: Token).GetAsyncEnumerator(Token);
        Assert.True(await first.MoveNextAsync());
        Assert.Null(first.Current.GetEvidence());
        var second = await client.GetResponseAsync("second", cancellationToken: Token);
        Assert.Equal(new RagEvidence(RagRetrievalOutcome.Empty, 0, 0, false, RagCitationStatus.Unprocessed, 0, 0),
            second.GetEvidence());
        Assert.True(await first.MoveNextAsync());
        Assert.True(await first.MoveNextAsync());
        Assert.Equal(new RagEvidence(RagRetrievalOutcome.Succeeded, 2, 2, true, RagCitationStatus.Resolved, 1, 0),
            first.Current.GetEvidence());
        Assert.False(await first.MoveNextAsync());
    }

    [Fact]
    public async Task Disabled_outer_stage_does_not_publish_untrusted_inner_evidence()
    {
        var update = new ChatResponseUpdate(ChatRole.Assistant, "text")
        {
            AdditionalProperties = new()
            {
                [RagCitations.EvidencePropertyKey] = new RagEvidence(RagRetrievalOutcome.Succeeded,
                    1, 1, true, RagCitationStatus.Resolved, 1, 0),
            },
        };
        using var inner = new FakeChatClient { Updates = [update] };
        using var client = new RagChatClient(inner, new FakeRetriever(TestCorpus.Two()));
        var response = await client.GetResponseAsync("question", cancellationToken: Token);
        Assert.Null(response.GetEvidence());
        Assert.Null(new ChatResponseUpdate
        {
            AdditionalProperties = new()
            { [RagCitations.EvidencePropertyKey] = "malformed" }
        }.GetEvidence());
    }

    [Theory]
    [InlineData("skip", RagRetrievalOutcome.Skipped, 0, 0, false, RagCitationStatus.Unprocessed, 0, 0)]
    [InlineData("failure", RagRetrievalOutcome.Failed, 0, 0, false, RagCitationStatus.Unprocessed, 0, 0)]
    [InlineData("empty", RagRetrievalOutcome.Empty, 0, 0, false, RagCitationStatus.Unprocessed, 0, 0)]
    [InlineData("budget", RagRetrievalOutcome.Succeeded, 1, 0, false, RagCitationStatus.Unprocessed, 0, 0)]
    [InlineData("continue", RagRetrievalOutcome.Succeeded, 1, 0, false, RagCitationStatus.Unprocessed, 0, 0)]
    [InlineData("formatter", RagRetrievalOutcome.Succeeded, 1, 1, false, RagCitationStatus.Resolved, 1, 0)]
    [InlineData("disabled", RagRetrievalOutcome.Succeeded, 1, 1, true, RagCitationStatus.Disabled, 0, 0)]
    [InlineData("none", RagRetrievalOutcome.Succeeded, 1, 1, true, RagCitationStatus.NoMarkers, 0, 0)]
    [InlineData("mixed", RagRetrievalOutcome.Succeeded, 1, 1, true, RagCitationStatus.PartiallyResolved, 2, 1)]
    [InlineData("invalid", RagRetrievalOutcome.Succeeded, 1, 1, true, RagCitationStatus.Unresolved, 0, 3)]
    [InlineData("contradiction", RagRetrievalOutcome.Succeeded, 1, 1, true, RagCitationStatus.Resolved, 1, 0)]
    [InlineData("extractive", RagRetrievalOutcome.Succeeded, 1, 1, true, RagCitationStatus.Resolved, 1, 0)]
    public async Task Both_modes_report_the_same_turn_facts(string scenario, RagRetrievalOutcome outcome,
        int retrieved, int included, bool attached, RagCitationStatus status, int resolved, int unresolved)
    {
        var retriever = scenario switch
        {
            "failure" => FakeRetriever.Throwing(new InvalidOperationException("private failure")),
            "empty" => new FakeRetriever([]),
            _ => new FakeRetriever([TestCorpus.Two()[0]]),
        };
        var options = new RagOptions
        {
            AttachEvidenceToResponse = true,
            ShouldRetrieve = (_, _) => scenario != "skip",
            MaxContextTokens = scenario is "budget" or "continue" ? 0 : 1024,
            ShortCircuitOnNoContext = scenario != "continue",
            ContextFormatter = scenario == "formatter" ? (_, _) => string.Empty : null,
            EmitCitations = scenario != "disabled",
        };
        var answer = scenario switch
        {
            "mixed" => "[1] [1] [9]",
            "invalid" => "[0] [9] [99999999999999999] [-1] [x]",
            "none" => "no markers",
            "contradiction" => "Warranty lasts only one day [1].",
            _ => "answer [1]",
        };
        using IChatClient inner = scenario == "extractive" ? new ExtractiveChatClient() : new FakeChatClient(answer);
        using var client = new RagChatClient(inner, retriever, options);
        var expected = new RagEvidence(outcome, retrieved, included, attached, status, resolved, unresolved);
        var stream = await client.GetStreamingResponseAsync("question", cancellationToken: Token).ToListAsync(Token);
        Assert.Equal(scenario is "budget" or "empty" or "extractive" ? 1 : 2, stream.Count);
        Assert.All(stream.SkipLast(1), u => Assert.Null(u.GetEvidence()));
        Assert.Equal(expected, stream[^1].GetEvidence());
        var response = await client.GetResponseAsync("question", cancellationToken: Token);
        Assert.Equal(string.Concat(stream.Select(u => u.Text)), response.Text);
        Assert.Equal(expected, response.GetEvidence());
        Assert.Equal(RagVerificationStatus.NotRun, response.GetEvidence()!.Verification);
        if (scenario is "budget" or "empty")
        {
            Assert.Equal(RagPrompts.DefaultNoContextAnswer, response.Text);
        }
        else if (scenario != "extractive")
        {
            Assert.Equal(answer, response.Text);
        }

        if (scenario == "skip")
        {
            Assert.False(response.AdditionalProperties!.ContainsKey(RagCitations.GroundedPropertyKey));
        }
        else
        {
            Assert.Equal(included > 0, response.AdditionalProperties![RagCitations.GroundedPropertyKey]);
        }
    }

    [Fact]
    public async Task Final_evidence_uses_included_ordinals_across_split_markers_and_message_ids()
    {
        using var inner = new FakeChatClient("\U0001F600 [", "1] [2", "] [1]") { MessageId = "turn" };
        using var client = new RagChatClient(inner, new FakeRetriever(TestCorpus.Two()), new()
        {
            AttachEvidenceToResponse = true,
            MaxContextTokens = 1,
            TokenCounter = block => block.Contains(TestCorpus.SecondText, StringComparison.Ordinal) ? 2 : 1,
        });
        var expected = new RagEvidence(RagRetrievalOutcome.Succeeded, 2, 1, true, RagCitationStatus.PartiallyResolved, 2, 1);
        var stream = await client.GetStreamingResponseAsync("question", cancellationToken: Token).ToListAsync(Token);
        Assert.Equal(expected, stream[^1].GetEvidence());
        var response = await client.GetResponseAsync("question", cancellationToken: Token);
        Assert.Equal(expected, response.GetEvidence());
        var text = Assert.Single(Assert.Single(response.Messages).Contents.OfType<TextContent>());
        var annotation = Assert.IsType<CitationAnnotation>(Assert.Single(text.Annotations!));
        Assert.Equal(2, annotation.AnnotatedRegions!.Count);
        foreach (var span in annotation.AnnotatedRegions.Cast<TextSpanAnnotatedRegion>())
        {
            Assert.Equal("[1]", response.Text[span.StartIndex!.Value..span.EndIndex!.Value]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Empty_model_stream_only_gets_a_terminal_update_when_enabled(bool skip)
    {
        using var inner = new FakeChatClient { Updates = [] };
        using var client = new RagChatClient(inner, new FakeRetriever(TestCorpus.Two()),
            new() { AttachEvidenceToResponse = true, ShouldRetrieve = (_, _) => !skip });
        var update = Assert.Single(await client.GetStreamingResponseAsync("question", cancellationToken: Token).ToListAsync(Token));
        Assert.Empty(update.Contents);
        var response = await client.GetResponseAsync("question", cancellationToken: Token);
        Assert.Empty(response.Text);
        Assert.NotNull(update.GetEvidence());
        Assert.Equal(update.GetEvidence(), response.GetEvidence());
    }

    [Fact]
    public async Task Shared_provider_properties_cannot_backfill_evidence_onto_earlier_updates()
    {
        var shared = new AdditionalPropertiesDictionary { ["provider"] = "kept" };
        using var inner = new FakeChatClient
        {
            Updates =
            [
                new(ChatRole.Assistant, "first") { AdditionalProperties = shared },
                new(ChatRole.Assistant, "last") { AdditionalProperties = shared },
            ],
        };
        using var client = new RagChatClient(inner, new FakeRetriever(TestCorpus.Two()), new() { AttachEvidenceToResponse = true });
        var updates = await client.GetStreamingResponseAsync("question", cancellationToken: Token).ToListAsync(Token);
        Assert.Null(updates[0].GetEvidence());
        Assert.NotNull(updates[1].GetEvidence());
        Assert.Single(shared);
    }

    [Fact]
    public async Task Only_the_outer_stage_publishes_evidence_and_hidden_sources_leave_only_spans()
    {
        static IEnumerable<ChatResponseUpdate> Conflicts()
        {
            var properties = new AdditionalPropertiesDictionary
            {
                [RagCitations.EvidencePropertyKey] = new RagEvidence(RagRetrievalOutcome.Empty, 0, 0, false,
                    RagCitationStatus.Unprocessed, 0, 0),
                [RagCitations.SourcesPropertyKey] = TestCorpus.Two(),
                [RagCitations.GroundedPropertyKey] = false,
                ["custom"] = "kept",
            };
            yield return new(ChatRole.Assistant, "answer ") { AdditionalProperties = properties };
            yield return new(ChatRole.Assistant, "[1]") { AdditionalProperties = properties };
        }

        using var inner = new FakeChatClient { Updates = Conflicts() };
        using var client = new RagChatClient(inner, new FakeRetriever(TestCorpus.Two()),
            new() { AttachEvidenceToResponse = true, AttachSourcesToResponse = false });
        var stream = await client.GetStreamingResponseAsync("question", cancellationToken: Token).ToListAsync(Token);
        Assert.Null(stream[0].GetEvidence());
        Assert.Equal(1, stream[^1].GetEvidence()!.ResolvedMarkers);
        var response = await client.GetResponseAsync("question", cancellationToken: Token);
        Assert.Equal(stream[^1].GetEvidence(), response.GetEvidence());
        Assert.Equal("kept", response.AdditionalProperties!["custom"]);
        Assert.False(response.AdditionalProperties.ContainsKey(RagCitations.SourcesPropertyKey));
        Assert.False(response.AdditionalProperties.ContainsKey(RagCitations.GroundedPropertyKey));
        var citation = Assert.Single(response.Messages.SelectMany(m => m.Contents)
            .SelectMany(c => c.Annotations ?? []).OfType<CitationAnnotation>());
        Assert.Single(citation.AnnotatedRegions!);
        Assert.Null(citation.FileId);
        Assert.Null(citation.Snippet);
        Assert.Null(citation.Url);
        Assert.Null(citation.Title);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_streams_do_not_publish_evidence(bool cancel)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        IEnumerable<ChatResponseUpdate> Interrupt()
        {
            yield return new(ChatRole.Assistant, "partial");
            yield return new(ChatRole.Assistant, "answer");
            if (cancel)
            {
                cts.Cancel();
                yield break;
            }

            throw new InvalidOperationException("generation failed");
        }

        using var inner = new FakeChatClient { Updates = Interrupt() };
        using var client = new RagChatClient(inner, new FakeRetriever(TestCorpus.Two()), new() { AttachEvidenceToResponse = true });
        await using var stream = client.GetStreamingResponseAsync("question", cancellationToken: cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await stream.MoveNextAsync());
        Assert.Null(stream.Current.GetEvidence());
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.MoveNextAsync().AsTask());
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => stream.MoveNextAsync().AsTask());
        }
    }
}
