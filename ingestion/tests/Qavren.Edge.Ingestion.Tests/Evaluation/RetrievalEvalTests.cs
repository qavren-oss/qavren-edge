using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Evaluation;

/// <summary>
/// Deterministic tier-1 validation for the retrieval evaluation fixtures and scoring mathematics
/// (Plan 05 §1–2). Runs on every CI leg with zero model or network dependency.
/// </summary>
public sealed class RetrievalEvalTests
{
    private const double Precision = 1e-12;

    private static readonly string[] RequiredQueryClasses =
    [
        "paraphrase",
        "exact-identifier",
        "repeated-boilerplate",
        "near-duplicate",
        "conflicting-versions",
        "cross-source-similar",
        "heading",
        "table",
        "no-answer",
        "empty-scope",
    ];

    [Fact]
    public void Committed_evaluation_corpus_validates_and_covers_all_required_classes_and_splits()
    {
        var corpus = RetrievalEvalFixture.LoadDefault();

        Assert.Equal("2026-12-26.1", corpus.Revision);
        Assert.NotEmpty(corpus.Rationale);
        Assert.True(corpus.Documents.Count >= 30);
        Assert.Equal(20, corpus.Documents.Count(d => d.SourceId == "prose"));

        var classes = corpus.Queries.Select(q => q.QueryClass).ToHashSet(StringComparer.Ordinal);
        foreach (var required in RequiredQueryClasses)
        {
            Assert.Contains(required, classes);
        }

        Assert.Contains(corpus.Queries, q => q.Split == "dev" && q.Answerable);
        Assert.Contains(corpus.Queries, q => q.Split == "held_out" && q.Answerable);
        Assert.Contains(corpus.Queries, q => q.Split == "dev" && !q.Answerable);
        Assert.Contains(corpus.Queries, q => q.Split == "held_out" && !q.Answerable);
    }

    [Fact]
    public void Validator_resolves_anchors_against_normalized_text_after_crlf_and_nbsp_folding()
    {
        const string Json = """
            {
              "revision": "norm-1",
              "rationale": "Verify CRLF and NBSP normalization before anchor matching.",
              "documents": [
                {
                  "sourceId": "s1",
                  "documentId": "d1.txt",
                  "mediaType": "text/plain",
                  "text": "Header line\r\nTarget\u00A0clause on line two."
                }
              ],
              "queries": [
                {
                  "id": "q1",
                  "queryClass": "paraphrase",
                  "split": "dev",
                  "text": "find target clause",
                  "answerable": true,
                  "rationale": "Normalized anchor match.",
                  "passages": [
                    {
                      "id": "p1",
                      "sourceId": "s1",
                      "documentId": "d1.txt",
                      "grade": 2,
                      "startChar": 12,
                      "endChar": 38,
                      "anchor": "Target clause on line two."
                    }
                  ]
                }
              ]
            }
            """;

        var corpus = RetrievalEvalFixture.LoadFromJson(Json);
        var passage = Assert.Single(Assert.Single(corpus.Queries).Passages);
        Assert.Equal(12, passage.StartChar);
        Assert.Equal(38, passage.EndChar);
        Assert.Equal("Target clause on line two.", passage.NormalizedAnchor);
    }

    [Theory]
    [MemberData(nameof(InvalidFixtures))]
    public void Validator_fails_fast_on_malformed_labels(string expectedSubstring, string invalidJson)
    {
        var error = Assert.Throws<InvalidOperationException>(() => RetrievalEvalFixture.LoadFromJson(invalidJson));
        Assert.Contains(expectedSubstring, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string, string> InvalidFixtures => new()
    {
        {
            "Duplicate document key",
            """
            {
              "revision": "bad-1",
              "rationale": "dup doc",
              "documents": [
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "alpha" },
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "beta" }
              ],
              "queries": []
            }
            """
        },
        {
            "Duplicate query id",
            """
            {
              "revision": "bad-2",
              "rationale": "dup query",
              "documents": [
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "alpha" }
              ],
              "queries": [
                { "id": "q1", "queryClass": "no-answer", "split": "dev", "text": "x", "answerable": false, "rationale": "r", "passages": [] },
                { "id": "q1", "queryClass": "no-answer", "split": "dev", "text": "y", "answerable": false, "rationale": "r", "passages": [] }
              ]
            }
            """
        },
        {
            "range [4, 2) is invalid",
            """
            {
              "revision": "bad-3",
              "rationale": "bad range",
              "documents": [
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "alpha beta" }
              ],
              "queries": [
                {
                  "id": "q1", "queryClass": "paraphrase", "split": "dev", "text": "x", "answerable": true, "rationale": "r",
                  "passages": [
                    { "id": "p1", "sourceId": "s1", "documentId": "a.txt", "grade": 1, "startChar": 4, "endChar": 2 }
                  ]
                }
              ]
            }
            """
        },
        {
            "missing document",
            """
            {
              "revision": "bad-4",
              "rationale": "missing doc",
              "documents": [
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "alpha" }
              ],
              "queries": [
                {
                  "id": "q1", "queryClass": "paraphrase", "split": "dev", "text": "x", "answerable": true, "rationale": "r",
                  "passages": [
                    { "id": "p1", "sourceId": "s1", "documentId": "missing.txt", "grade": 1, "anchor": "alpha" }
                  ]
                }
              ]
            }
            """
        },
        {
            "ambiguous",
            """
            {
              "revision": "bad-5",
              "rationale": "ambiguous anchor",
              "documents": [
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "repeat phrase and repeat phrase" }
              ],
              "queries": [
                {
                  "id": "q1", "queryClass": "paraphrase", "split": "dev", "text": "x", "answerable": true, "rationale": "r",
                  "passages": [
                    { "id": "p1", "sourceId": "s1", "documentId": "a.txt", "grade": 1, "anchor": "repeat phrase" }
                  ]
                }
              ]
            }
            """
        },
        {
            "non-positive grade",
            """
            {
              "revision": "bad-6",
              "rationale": "negative grade",
              "documents": [
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "unique phrase" }
              ],
              "queries": [
                {
                  "id": "q1", "queryClass": "paraphrase", "split": "dev", "text": "x", "answerable": true, "rationale": "r",
                  "passages": [
                    { "id": "p1", "sourceId": "s1", "documentId": "a.txt", "grade": -1, "anchor": "unique phrase" }
                  ]
                }
              ]
            }
            """
        },
        {
            "no accessible relevant passages",
            """
            {
              "revision": "bad-7",
              "rationale": "inaccessible evidence",
              "documents": [
                { "sourceId": "s1", "documentId": "a.txt", "mediaType": "text/plain", "text": "unique phrase" },
                { "sourceId": "s2", "documentId": "b.txt", "mediaType": "text/plain", "text": "other text" }
              ],
              "queries": [
                {
                  "id": "q1",
                  "queryClass": "cross-source-similar",
                  "split": "dev",
                  "text": "x",
                  "scope": { "sourceIds": ["s2"] },
                  "answerable": true,
                  "rationale": "r",
                  "passages": [
                    { "id": "p1", "sourceId": "s1", "documentId": "a.txt", "grade": 2, "anchor": "unique phrase" }
                  ]
                }
              ]
            }
            """
        },
    };

    [Fact]
    public void Worked_example_B_A_C_with_relevant_A_and_C_matches_hand_calculated_metrics_at_K2()
    {
        var fixture = RetrievalEvalFixture.LoadHandRanked();
        var workedCase = fixture.Cases.Single(c => c.Id == "worked-bac-k2");
        var query = fixture.Corpus.Queries.Single(q => q.Id == workedCase.QueryId);

        var result = RetrievalScorer.ScoreQuery(query, workedCase.Hits, workedCase.K);

        var expectedNdcg2 = (1.0 / Math.Log2(3.0)) / (1.0 + (1.0 / Math.Log2(3.0)));

        Assert.True(result.IsolationPassed);
        Assert.Equal(0, result.ScopeViolations);

        Assert.Equal(0.5, result.Passage.RecallAtK, Precision);
        Assert.Equal(0.5, result.Passage.ReciprocalRank, Precision);
        Assert.Equal(expectedNdcg2, result.Passage.NdcgAtK, Precision);

        Assert.Equal(0.5, result.Document.RecallAtK, Precision);
        Assert.Equal(0.5, result.Document.ReciprocalRank, Precision);
        Assert.Equal(expectedNdcg2, result.Document.NdcgAtK, Precision);
    }

    [Fact]
    public void Hand_ranked_fixture_cases_match_expected_passage_document_and_isolation_outcomes()
    {
        var fixture = RetrievalEvalFixture.LoadHandRanked();
        var queries = fixture.Corpus.Queries.ToDictionary(q => q.Id, StringComparer.Ordinal);

        foreach (var testCase in fixture.Cases)
        {
            var result = RetrievalScorer.ScoreQuery(queries[testCase.QueryId], testCase.Hits, testCase.K);

            Assert.Equal(testCase.ExpectedIsolationPassed, result.IsolationPassed);
            Assert.Equal(testCase.ExpectedScopeViolations, result.ScopeViolations);
            Assert.Equal(testCase.ExpectedPassageRecall, result.Passage.RecallAtK, Precision);
            Assert.Equal(testCase.ExpectedPassageMrr, result.Passage.ReciprocalRank, Precision);
            Assert.Equal(testCase.ExpectedDocumentRecall, result.Document.RecallAtK, Precision);
            Assert.Equal(testCase.ExpectedDocumentMrr, result.Document.ReciprocalRank, Precision);
        }
    }

    [Fact]
    public void Multi_anchor_hit_credits_highest_grade_breaks_ties_by_anchor_id_and_zeros_later_duplicates()
    {
        var fixture = RetrievalEvalFixture.LoadHandRanked();
        var multiQuery = fixture.Corpus.Queries.Single(q => q.Id == "hq-multi-anchor");
        var docAFullText = fixture.Corpus.Documents.Single(d => d.DocumentId == "doc-a.txt").RawText;

        // Hit 1 spans BOTH anchors (grade 2 + grade 1): credits 'a-high' (grade 2).
        // Hit 2 repeats only 'a-high': already matched, so earns 0 gain and consumes rank 2!
        // Hit 3 spans BOTH anchors again: credits remaining unmatched 'a-low' (grade 1) at rank 3.
        var hits = new[]
        {
            new RetrievedHit("src-main", "doc-a.txt", docAFullText, Ordinal: 0, Score: 0.1),
            new RetrievedHit("src-main", "doc-a.txt", "Primary recovery step: drain node alpha before rotating cluster certificates.", Ordinal: 1, Score: 0.2),
            new RetrievedHit("src-main", "doc-a.txt", docAFullText, Ordinal: 2, Score: 0.3),
        };

        var result = RetrievalScorer.ScoreQuery(multiQuery, hits, k: 3);

        Assert.Equal("a-high", result.Hits[0].MatchedAnchorId);
        Assert.Equal(2, result.Hits[0].CreditedGrade);

        Assert.Null(result.Hits[1].MatchedAnchorId);
        Assert.Equal(0, result.Hits[1].CreditedGrade);

        Assert.Equal("a-low", result.Hits[2].MatchedAnchorId);
        Assert.Equal(1, result.Hits[2].CreditedGrade);

        // DCG@3 = (2^2 - 1)/log2(2) + 0/log2(3) + (2^1 - 1)/log2(4) = 3 + 0.5 = 3.5
        // IDCG@3 = (2^2 - 1)/log2(2) + (2^1 - 1)/log2(3) = 3 + 1/log2(3)
        var expectedDcg = 3.0 + (1.0 / Math.Log2(4.0));
        var expectedIdcg = 3.0 + (1.0 / Math.Log2(3.0));
        Assert.Equal(1.0, result.Passage.RecallAtK, Precision);
        Assert.Equal(1.0, result.Passage.ReciprocalRank, Precision);
        Assert.Equal(expectedDcg / expectedIdcg, result.Passage.NdcgAtK, Precision);

        // Collapsed document view sees doc-a once at rank 1 with max grade 2 -> nDCG = 1.0.
        Assert.Equal(1.0, result.Document.NdcgAtK, Precision);

        // Equal-grade tie-breaker check: 'anchor-a' wins over 'anchor-b' by Ordinal ID even though
        // 'anchor-b' is declared first in JSON.
        var tieQuery = fixture.Corpus.Queries.Single(q => q.Id == "hq-tie-anchors");
        var tieResult = RetrievalScorer.ScoreQuery(tieQuery, [hits[0]], k: 2);
        Assert.Equal("anchor-a", tieResult.Hits[0].MatchedAnchorId);
    }

    [Fact]
    public void Empty_results_and_no_answer_policies_are_reported_separately_from_answerable_denominators()
    {
        var fixture = RetrievalEvalFixture.LoadHandRanked();
        var hitsByQuery = new Dictionary<string, IReadOnlyList<RetrievedHit>>(StringComparer.Ordinal)
        {
            ["hq-bac"] = [],
            ["hq-multi-anchor"] = [],
            ["hq-tie-anchors"] = [],
            ["hq-scoped"] = [],
            ["hq-empty-scope"] = [],
            ["hq-no-answer"] =
            [
                new RetrievedHit("src-main", "doc-b.txt", "Cafeteria lunch service", Score: 0.62),
            ],
        };

        // 1. Without a declared policy, abstention / false-answer counts stay null.
        var unthresholded = RetrievalScorer.ScoreCorpus("empty-run", fixture.Corpus, hitsByQuery, k: 3);
        Assert.Equal(4, unthresholded.Overall.AnswerableQueryCount);
        Assert.Equal(0.0, unthresholded.Overall.PassageRecallAtK, Precision);
        Assert.Equal(0.0, unthresholded.Overall.PassageMrr, Precision);
        Assert.Equal(0.0, unthresholded.Overall.PassageNdcgAtK, Precision);
        Assert.Equal(2, unthresholded.NoAnswer.NoAnswerQueryCount);
        Assert.Equal(1, unthresholded.NoAnswer.EmptyResultQueryCount);
        Assert.Null(unthresholded.NoAnswer.AbstainedCount);
        Assert.Null(unthresholded.NoAnswer.FalseAnswerCount);

        // 2. With a strict distance threshold <= 0.35, hq-empty-scope (empty) and hq-no-answer (0.62 > 0.35) both abstain.
        var strictPolicy = new NoAnswerPolicy("cosine-distance<=0.35", RetrievalScorePolarity.DistanceLowerIsBetter, 0.35);
        var abstaining = RetrievalScorer.ScoreCorpus("strict-run", fixture.Corpus, hitsByQuery, k: 3, strictPolicy);
        Assert.Equal(2, abstaining.NoAnswer.AbstainedCount);
        Assert.Equal(0, abstaining.NoAnswer.FalseAnswerCount);

        // 3. With a loose distance threshold <= 0.80, hq-no-answer (0.62 <= 0.80) triggers 1 false answer.
        var loosePolicy = new NoAnswerPolicy("cosine-distance<=0.80", RetrievalScorePolarity.DistanceLowerIsBetter, 0.80);
        var falseTrigger = RetrievalScorer.ScoreCorpus("loose-run", fixture.Corpus, hitsByQuery, k: 3, loosePolicy);
        Assert.Equal(1, falseTrigger.NoAnswer.AbstainedCount);
        Assert.Equal(1, falseTrigger.NoAnswer.FalseAnswerCount);

        // 4. Empty scope fails isolation immediately if even one hit is returned.
        var leakedEmptyScope = RetrievalScorer.ScoreQuery(
            fixture.Corpus.Queries.Single(q => q.Id == "hq-empty-scope"),
            [new RetrievedHit("src-main", "doc-a.txt", "leaked")],
            k: 3);
        Assert.False(leakedEmptyScope.IsolationPassed);
        Assert.Equal(1, leakedEmptyScope.ScopeViolations);
    }

    [Fact]
    public void Paired_comparison_tracks_wins_losses_ties_and_largest_regressions_by_query_class()
    {
        var fixture = RetrievalEvalFixture.LoadHandRanked();
        var docA = fixture.Corpus.Documents.Single(d => d.DocumentId == "doc-a.txt").RawText;
        var docB = fixture.Corpus.Documents.Single(d => d.DocumentId == "doc-b.txt").RawText;

        var baselineHits = new Dictionary<string, IReadOnlyList<RetrievedHit>>(StringComparer.Ordinal)
        {
            ["hq-bac"] = [new RetrievedHit("src-main", "doc-a.txt", docA)],
            ["hq-multi-anchor"] = [new RetrievedHit("src-main", "doc-b.txt", docB)],
            ["hq-tie-anchors"] = [new RetrievedHit("src-main", "doc-a.txt", docA)],
            ["hq-scoped"] = [new RetrievedHit("src-main", "doc-a.txt", docA)],
        };

        var candidateHits = new Dictionary<string, IReadOnlyList<RetrievedHit>>(StringComparer.Ordinal)
        {
            ["hq-bac"] = [new RetrievedHit("src-main", "doc-b.txt", docB)], // loss in 'paraphrase'
            ["hq-multi-anchor"] = [new RetrievedHit("src-main", "doc-a.txt", docA)], // win in 'near-duplicate'
            ["hq-tie-anchors"] = [new RetrievedHit("src-main", "doc-a.txt", docA)], // tie
            ["hq-scoped"] = [new RetrievedHit("src-main", "doc-a.txt", docA)], // tie
        };

        var baseRun = RetrievalScorer.ScoreCorpus("base", fixture.Corpus, baselineHits, k: 2);
        var candRun = RetrievalScorer.ScoreCorpus("cand", fixture.Corpus, candidateHits, k: 2);

        var diff = RetrievalScorer.Compare(baseRun, candRun);
        Assert.Equal(4, diff.ComparedAnswerableQueries);
        Assert.Equal(1, diff.PassageWins);
        Assert.Equal(1, diff.PassageLosses);
        Assert.Equal(2, diff.PassageTies);

        var regression = Assert.Single(diff.LargestRegressionsByClass);
        Assert.Equal("paraphrase", regression.QueryClass);
        Assert.Equal("hq-bac", regression.QueryId);
        Assert.True(regression.PassageNdcgDelta < 0.0);
    }
}
