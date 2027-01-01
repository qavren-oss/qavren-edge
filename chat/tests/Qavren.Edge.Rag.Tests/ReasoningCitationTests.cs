using Microsoft.Extensions.AI;
using Qavren.Edge.Rag.Tests.Fakes;
using Xunit;

namespace Qavren.Edge.Rag.Tests;

public sealed class ReasoningCitationTests
{
    [Theory]
    [InlineData("answer [2]", RagCitationStatus.Resolved, 1)]
    [InlineData("answer", RagCitationStatus.NoMarkers, 0)]
    public async Task ReasoningMarkersDoNotAffectCitationsOrEvidence(string answer, RagCitationStatus status, int resolved)
    {
        static FakeChatClient Leaf(string answer) => new()
        {
            Updates =
            [
                new(ChatRole.Assistant, [new TextReasoningContent("thinking [1] [9]")]) { MessageId = "turn" },
                new(ChatRole.Assistant, answer) { MessageId = "turn" },
                new(ChatRole.Assistant, (string?)null) { MessageId = "turn", FinishReason = ChatFinishReason.Stop },
            ],
        };

        var token = TestContext.Current.CancellationToken;
        using var streaming = new RagChatClient(Leaf(answer), new FakeRetriever(TestCorpus.Two()),
            new() { AttachEvidenceToResponse = true });
        var updates = await streaming.GetStreamingResponseAsync("question", cancellationToken: token).ToListAsync(token);
        Assert.Equal(answer, string.Concat(updates.Select(u => u.Text)));
        Assert.Equal("thinking [1] [9]", Assert.Single(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>()).Text);
        Assert.Equal(status, updates[^1].GetEvidence()!.CitationStatus);
        Assert.Equal(resolved, updates[^1].GetEvidence()!.ResolvedMarkers);
        Assert.Equal(0, updates[^1].GetEvidence()!.UnresolvedMarkers);

        using var nonStreaming = new RagChatClient(Leaf(answer), new FakeRetriever(TestCorpus.Two()),
            new() { AttachEvidenceToResponse = true });
        var response = await nonStreaming.GetResponseAsync("question", cancellationToken: token);
        Assert.Equal(answer, response.Text);
        Assert.Equal(status, response.GetEvidence()!.CitationStatus);
        Assert.Equal(resolved, response.GetEvidence()!.ResolvedMarkers);
        Assert.Equal(0, response.GetEvidence()!.UnresolvedMarkers);

        foreach (var contents in new[]
        {
            updates.SelectMany(u => u.Contents),
            response.Messages.SelectMany(m => m.Contents),
        })
        {
            var citations = contents.SelectMany(c => c.Annotations ?? []).OfType<CitationAnnotation>().ToList();
            Assert.Equal(resolved, citations.Count);
            foreach (var citation in citations)
            {
                Assert.Equal("chunk-b", citation.FileId);
                var span = Assert.Single(citation.AnnotatedRegions!.OfType<TextSpanAnnotatedRegion>());
                Assert.Equal("[2]", answer[span.StartIndex!.Value..span.EndIndex!.Value]);
            }
        }
    }
}
