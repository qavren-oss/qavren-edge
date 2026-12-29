using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Qavren.Edge.Rag.Tests.Fakes;
using Xunit;

namespace Qavren.Edge.Rag.Tests;

/// <summary>
/// Plan 05 §2: replays labeled retrieval passages from <c>fixtures/retrieval-eval.json</c> through
/// <see cref="RagChatClient"/> over <see cref="ExtractiveChatClient"/> and <see cref="FakeChatClient"/>,
/// measuring lexical marker resolution, citations to relevant passages, unsupported answers, and
/// no-answer abstentions separately without conflating retrieval quality with semantic entailment.
/// </summary>
public sealed partial class AnswerCitationEvaluationTests
{
    private const double Precision = 1e-12;

    [Fact]
    public async Task Extractive_replay_over_labeled_fixture_passages_resolves_every_marker_and_tracks_relevant_citation_precision()
    {
        var labeled = LoadLabeledQuery("q-exact-id-err7429");
        var sources = new[]
        {
            new RagSource("ops-runbooks/fault-codes.md#err7421", "Fault code ERR-7421-A indicates a transient read retry on NVMe slot zero.")
            {
                Score = 0.25,
                ScoreKind = RetrievalScoreKind.Distance,
            },
            new RagSource("ops-runbooks/fault-codes.md#err7429", labeled.RelevantTexts[0])
            {
                Score = 0.08,
                ScoreKind = RetrievalScoreKind.Distance,
            },
        };

        // RagPrompts.Format ranks lower Distance first, so err7429 becomes [1] and distractor err7421 becomes [2].
        using var floor = new ExtractiveChatClient(new ExtractiveChatOptions { MaxSources = 1 });
        using var client = new ChatClientBuilder(floor)
            .UseRag(new FakeRetriever(sources), o => o.AttachEvidenceToResponse = true)
            .Build();

        var response = await client
            .GetResponseAsync([new ChatMessage(ChatRole.User, labeled.QueryText)], cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var metrics = EvaluateResponse(
            response,
            answerable: true,
            relevantSourceIds: new HashSet<string>(StringComparer.Ordinal) { "ops-runbooks/fault-codes.md#err7429" });

        var evidence = Assert.IsType<RagEvidence>(response.GetEvidence());
        Assert.Equal(metrics.ResolvedMarkerOccurrences, evidence.ResolvedMarkers);
        Assert.Equal(metrics.UnresolvedMarkerOccurrences, evidence.UnresolvedMarkers);
        Assert.Equal(RagVerificationStatus.NotRun, evidence.Verification);
        Assert.Equal(1, metrics.TotalMarkerOccurrences);
        Assert.Equal(1, metrics.ResolvedMarkerOccurrences);
        Assert.Equal(0, metrics.UnresolvedMarkerOccurrences);
        Assert.Equal(1.0, metrics.MarkerResolutionRate, Precision);

        Assert.Equal(1, metrics.RelevantCitationCount);
        Assert.Equal(0, metrics.DistractorCitationCount);
        Assert.Equal(1.0, metrics.RelevantCitationPrecision, Precision);
        Assert.Equal(1.0, metrics.RelevantCitationRecall, Precision);
        Assert.False(metrics.IsUnsupportedAnswer);
        Assert.False(metrics.Abstained);
    }

    [Fact]
    public async Task Fake_generated_answers_separate_unresolved_markers_distractor_citations_and_unsupported_claims()
    {
        var labeled = LoadLabeledQuery("q-heading-key-compromise");
        var relevantId = "security-guide/credential-lifecycle.md#emergency";
        var distractorId = "security-guide/credential-lifecycle.md#annual";

        var sources = new[]
        {
            new RagSource(distractorId, "Conduct routine annual rollover during the second maintenance window of April.")
            {
                Score = 0.030,
                ScoreKind = RetrievalScoreKind.Relevance,
            },
            new RagSource(relevantId, labeled.RelevantTexts[0])
            {
                Score = 0.025,
                ScoreKind = RetrievalScoreKind.Relevance,
            },
        };

        var relevantSet = new HashSet<string>(StringComparer.Ordinal) { relevantId };

        // Case A: model cites relevant passage [2] twice and emits one bogus [9] marker.
        using var mixedLeaf = new FakeChatClient(
            "Publish the standby public verifier first [2], wait ten minutes, then revoke the signer [2]. See appendix [9].");
        using var mixedClient = new ChatClientBuilder(mixedLeaf)
            .UseRag(new FakeRetriever(sources), o => o.AttachEvidenceToResponse = true)
            .Build();

        var mixedResponse = await mixedClient
            .GetResponseAsync([new ChatMessage(ChatRole.User, labeled.QueryText)], cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var mixed = EvaluateResponse(mixedResponse, answerable: true, relevantSet);
        Assert.Equal(3, mixed.TotalMarkerOccurrences);
        Assert.Equal(mixed.ResolvedMarkerOccurrences, mixedResponse.GetEvidence()!.ResolvedMarkers);
        Assert.Equal(mixed.UnresolvedMarkerOccurrences, mixedResponse.GetEvidence()!.UnresolvedMarkers);
        Assert.Equal(2, mixed.ResolvedMarkerOccurrences);
        Assert.Equal(1, mixed.UnresolvedMarkerOccurrences);
        Assert.Equal(2.0 / 3.0, mixed.MarkerResolutionRate, Precision);
        Assert.Equal(1, mixed.RelevantCitationCount);
        Assert.Equal(0, mixed.DistractorCitationCount);
        Assert.Equal(1.0, mixed.RelevantCitationPrecision, Precision);
        Assert.Equal(1.0, mixed.RelevantCitationRecall, Precision);
        Assert.False(mixed.IsUnsupportedAnswer);

        // Case B: model cites only distractor [1] -> marker resolves cleanly, but relevant citation recall is 0.
        using var distractorLeaf = new FakeChatClient("Run the ceremony during April [1].");
        using var distractorClient = new ChatClientBuilder(distractorLeaf)
            .UseRag(new FakeRetriever(sources), o => o.AttachEvidenceToResponse = true)
            .Build();

        var distractorResponse = await distractorClient
            .GetResponseAsync([new ChatMessage(ChatRole.User, labeled.QueryText)], cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var distractorOnly = EvaluateResponse(distractorResponse, answerable: true, relevantSet);
        Assert.Equal(RagCitationStatus.Resolved, distractorResponse.GetEvidence()!.CitationStatus);
        Assert.Equal(RagVerificationStatus.NotRun, distractorResponse.GetEvidence()!.Verification);
        Assert.Equal(1.0, distractorOnly.MarkerResolutionRate, Precision);
        Assert.Equal(0, distractorOnly.RelevantCitationCount);
        Assert.Equal(1, distractorOnly.DistractorCitationCount);
        Assert.Equal(0.0, distractorOnly.RelevantCitationPrecision, Precision);
        Assert.Equal(0.0, distractorOnly.RelevantCitationRecall, Precision);
        Assert.True(distractorOnly.CitesOnlyDistractors);
        Assert.False(distractorOnly.IsUnsupportedAnswer);

        // Case C: model emits substantive prose with zero resolved citations (only bogus [7]) -> unsupported answer.
        using var uncitedLeaf = new FakeChatClient("Rotate keys every Tuesday at midnight [7].");
        using var uncitedClient = new ChatClientBuilder(uncitedLeaf)
            .UseRag(new FakeRetriever(sources), o => o.AttachEvidenceToResponse = true)
            .Build();

        var uncitedResponse = await uncitedClient
            .GetResponseAsync([new ChatMessage(ChatRole.User, labeled.QueryText)], cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var uncited = EvaluateResponse(uncitedResponse, answerable: true, relevantSet);
        Assert.Equal(1, uncited.TotalMarkerOccurrences);
        Assert.Equal(RagCitationStatus.Unresolved, uncitedResponse.GetEvidence()!.CitationStatus);
        Assert.Equal(0, uncited.ResolvedMarkerOccurrences);
        Assert.Equal(1, uncited.UnresolvedMarkerOccurrences);
        Assert.True(uncited.IsUnsupportedAnswer);
    }

    [Fact]
    public async Task No_answer_queries_distinguish_threshold_abstention_from_unthresholded_false_extractive_answers()
    {
        var noAnswer = LoadLabeledQuery("q-no-answer-bgp");
        var distractor = new RagSource("prose/roof.txt#0", "Water is coming through the roof after last night's storm.")
        {
            Score = 0.78,
            ScoreKind = RetrievalScoreKind.Distance,
        };

        // 1. Threshold-filtered retriever drops weak hit (0.78 > 0.45) -> middleware short-circuits and abstains.
        using var abstainingFloor = new ExtractiveChatClient();
        using var abstainingClient = new ChatClientBuilder(abstainingFloor)
            .UseRag(new ThresholdedFakeRetriever([distractor], maxDistance: 0.45))
            .Build();

        var abstainedResponse = await abstainingClient
            .GetResponseAsync([new ChatMessage(ChatRole.User, noAnswer.QueryText)], cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var abstainedMetrics = EvaluateResponse(abstainedResponse, answerable: false, relevantSourceIds: new HashSet<string>(StringComparer.Ordinal));
        Assert.True(abstainedMetrics.Abstained);
        Assert.False(abstainedMetrics.IsFalseAnswer);
        Assert.Equal(0, abstainedMetrics.TotalMarkerOccurrences);

        // 2. Without a distance threshold, extractive floor quotes the unrelated passage -> counted as false answer.
        using var unthresholdedFloor = new ExtractiveChatClient();
        using var unthresholdedClient = new ChatClientBuilder(unthresholdedFloor)
            .UseRag(new FakeRetriever([distractor]))
            .Build();

        var falseResponse = await unthresholdedClient
            .GetResponseAsync([new ChatMessage(ChatRole.User, noAnswer.QueryText)], cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var falseMetrics = EvaluateResponse(falseResponse, answerable: false, relevantSourceIds: new HashSet<string>(StringComparer.Ordinal));
        Assert.False(falseMetrics.Abstained);
        Assert.True(falseMetrics.IsFalseAnswer);
        Assert.Equal(1, falseMetrics.DistractorCitationCount);
    }

    private static AnswerEvaluationMetrics EvaluateResponse(
        ChatResponse response,
        bool answerable,
        IReadOnlySet<string> relevantSourceIds)
    {
        var text = response.Text;
        var grounded = response.AdditionalProperties is { } props
            && props.TryGetValue(RagCitations.GroundedPropertyKey, out var gVal)
            && gVal is true;

        var abstained = !grounded
            && string.Equals(text, RagPrompts.DefaultNoContextAnswer, StringComparison.Ordinal);

        var totalMarkers = 0;
        foreach (var _ in LexicalMarkerRegex().EnumerateMatches(text))
        {
            totalMarkers++;
        }

        var citations = response.Messages
            .SelectMany(m => m.Contents)
            .OfType<TextContent>()
            .Where(c => c.Annotations is { Count: > 0 })
            .SelectMany(c => c.Annotations!)
            .OfType<CitationAnnotation>()
            .ToList();

        var resolvedOccurrences = 0;
        var relevantCited = 0;
        var distractorCited = 0;

        foreach (var citation in citations)
        {
            var regions = citation.AnnotatedRegions?.OfType<TextSpanAnnotatedRegion>().ToList() ?? [];
            foreach (var region in regions)
            {
                var slice = text[region.StartIndex!.Value..region.EndIndex!.Value];
                Assert.Matches(@"^\[\d+\]$", slice);
                resolvedOccurrences++;
            }

            if (citation.FileId is not null && relevantSourceIds.Contains(citation.FileId))
            {
                relevantCited++;
            }
            else
            {
                distractorCited++;
            }
        }

        var unresolved = Math.Max(0, totalMarkers - resolvedOccurrences);
        var markerRate = totalMarkers == 0 ? 1.0 : resolvedOccurrences / (double)totalMarkers;
        var totalDistinctCitations = relevantCited + distractorCited;
        var precision = totalDistinctCitations == 0 ? 0.0 : relevantCited / (double)totalDistinctCitations;
        var recall = relevantSourceIds.Count == 0 ? 0.0 : relevantCited / (double)relevantSourceIds.Count;

        var isUnsupported = !abstained && text.Length > 0 && totalDistinctCitations == 0;
        var citesOnlyDistractors = answerable && totalDistinctCitations > 0 && relevantCited == 0;
        var isFalseAnswer = !answerable && !abstained;

        return new AnswerEvaluationMetrics(
            TotalMarkerOccurrences: totalMarkers,
            ResolvedMarkerOccurrences: resolvedOccurrences,
            UnresolvedMarkerOccurrences: unresolved,
            MarkerResolutionRate: markerRate,
            RelevantCitationCount: relevantCited,
            DistractorCitationCount: distractorCited,
            RelevantCitationPrecision: precision,
            RelevantCitationRecall: recall,
            Abstained: abstained,
            IsUnsupportedAnswer: isUnsupported,
            CitesOnlyDistractors: citesOnlyDistractors,
            IsFalseAnswer: isFalseAnswer);
    }

    private static (string QueryText, IReadOnlyList<string> RelevantTexts) LoadLabeledQuery(string queryId)
    {
        var assembly = typeof(AnswerCitationEvaluationTests).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .Single(n => string.Equals(n.Replace('\\', '/'), "fixtures/retrieval-eval.json", StringComparison.Ordinal));

        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        using var json = JsonDocument.Parse(reader.ReadToEnd());

        var docs = new Dictionary<(string SourceId, string DocumentId), string>();
        foreach (var doc in json.RootElement.GetProperty("documents").EnumerateArray())
        {
            docs[(doc.GetProperty("sourceId").GetString()!, doc.GetProperty("documentId").GetString()!)] =
                doc.GetProperty("text").GetString()!;
        }

        foreach (var q in json.RootElement.GetProperty("queries").EnumerateArray())
        {
            if (!string.Equals(q.GetProperty("id").GetString(), queryId, StringComparison.Ordinal))
            {
                continue;
            }

            var queryText = q.GetProperty("text").GetString()!;
            var passages = new List<string>();
            foreach (var p in q.GetProperty("passages").EnumerateArray())
            {
                if (p.TryGetProperty("anchor", out var anchor) && anchor.ValueKind == JsonValueKind.String)
                {
                    passages.Add(anchor.GetString()!);
                }
                else
                {
                    var key = (p.GetProperty("sourceId").GetString()!, p.GetProperty("documentId").GetString()!);
                    passages.Add(docs[key]);
                }
            }

            return (queryText, passages);
        }

        throw new InvalidOperationException($"Query '{queryId}' not found in fixtures/retrieval-eval.json.");
    }

    [GeneratedRegex(@"\[(\d+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex LexicalMarkerRegex();

    private sealed record AnswerEvaluationMetrics(
        int TotalMarkerOccurrences,
        int ResolvedMarkerOccurrences,
        int UnresolvedMarkerOccurrences,
        double MarkerResolutionRate,
        int RelevantCitationCount,
        int DistractorCitationCount,
        double RelevantCitationPrecision,
        double RelevantCitationRecall,
        bool Abstained,
        bool IsUnsupportedAnswer,
        bool CitesOnlyDistractors,
        bool IsFalseAnswer);

    private sealed class ThresholdedFakeRetriever(IReadOnlyList<RagSource> items, double maxDistance) : IEdgeRetriever
    {
        public string Name => "thresholded-fake";

        public ValueTask<IReadOnlyList<RagSource>> RetrieveAsync(
            string query,
            RetrievalRequest request,
            CancellationToken cancellationToken = default)
        {
            var filtered = items
                .Where(s => s.ScoreKind != RetrievalScoreKind.Distance || s.Score <= maxDistance)
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<RagSource>>(filtered);
        }
    }
}
