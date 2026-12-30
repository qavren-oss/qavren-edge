using Qavren.Edge.Ingestion.Internal;

namespace Qavren.Edge.Ingestion.Tests.Evaluation;

/// <summary>One ranked hit supplied to <see cref="RetrievalScorer"/>.</summary>
internal sealed record RetrievedHit(
    string SourceId,
    string DocumentId,
    string Text,
    int Ordinal = 0,
    double Score = 0.0)
{
    public EvalDocumentKey DocumentKey => new(SourceId, DocumentId);
}

/// <summary>Privacy-safe per-hit scoring trace without document or query text.</summary>
internal sealed record ScoredHitTrace(
    int Rank,
    string SourceId,
    string DocumentId,
    int Ordinal,
    double Score,
    bool InScope,
    string? MatchedAnchorId,
    int CreditedGrade);

/// <summary>Recall@K, ReciprocalRank, DCG@K, IDCG@K, and nDCG@K for one view (passage or document).</summary>
internal sealed record MetricViewScores(
    int K,
    int RelevantTargetCount,
    int MatchedTargetCount,
    double RecallAtK,
    double ReciprocalRank,
    double DcgAtK,
    double IdcgAtK,
    double NdcgAtK);

/// <summary>Per-query retrieval evaluation outcome separating passage view, document view, and scope isolation.</summary>
internal sealed record QueryEvaluationResult(
    string QueryId,
    string QueryClass,
    string Split,
    bool Answerable,
    bool IsolationPassed,
    int ScopeViolations,
    MetricViewScores Passage,
    MetricViewScores Document,
    IReadOnlyList<ScoredHitTrace> Hits);

/// <summary>Macro-averaged retrieval metrics over answerable queries for a slice (overall, dev, or held_out).</summary>
internal sealed record AnswerableAggregateMetrics(
    string Slice,
    int K,
    string AveragingRule,
    int AnswerableQueryCount,
    double PassageRecallAtK,
    double PassageMrr,
    double PassageNdcgAtK,
    double DocumentRecallAtK,
    double DocumentMrr,
    double DocumentNdcgAtK);

/// <summary>
/// Explicit abstention policy for unanswerable queries. False answers and abstentions are measured
/// only when a caller declares a concrete policy.
/// </summary>
internal sealed record NoAnswerPolicy(
    string Name,
    RetrievalScorePolarity Polarity,
    double? Threshold = null);

/// <summary>Direction of numeric retrieval scores when evaluating a <see cref="NoAnswerPolicy"/>.</summary>
internal enum RetrievalScorePolarity
{
    /// <summary>Lower is closer (for example cosine distance).</summary>
    DistanceLowerIsBetter,

    /// <summary>Higher is better (for example RRF hybrid relevance).</summary>
    RelevanceHigherIsBetter,
}

/// <summary>Separate outcome report for unanswerable queries (<c>answerable == false</c>).</summary>
internal sealed record NoAnswerEvaluationSummary(
    int NoAnswerQueryCount,
    int EmptyResultQueryCount,
    string? DeclaredPolicyName,
    double? Threshold,
    int? AbstainedCount,
    int? FalseAnswerCount);

/// <summary>Complete scored summary for one configuration run across a corpus.</summary>
internal sealed record CorpusEvaluationSummary(
    string ConfigId,
    int K,
    int TotalQueries,
    bool AllIsolationsPassed,
    int TotalScopeViolations,
    AnswerableAggregateMetrics Overall,
    AnswerableAggregateMetrics Dev,
    AnswerableAggregateMetrics HeldOut,
    NoAnswerEvaluationSummary NoAnswer,
    IReadOnlyList<QueryEvaluationResult> Queries);

/// <summary>Largest paired nDCG@K drop within a single <c>queryClass</c>.</summary>
internal sealed record ClassRegressionEntry(
    string QueryClass,
    string QueryId,
    string Split,
    double BaselinePassageNdcg,
    double CandidatePassageNdcg,
    double PassageNdcgDelta);

/// <summary>Paired query-by-query comparison between two runs on the same query set and K.</summary>
internal sealed record PairedRunComparison(
    string BaselineConfigId,
    string CandidateConfigId,
    string SplitFilter,
    int K,
    int ComparedAnswerableQueries,
    int PassageWins,
    int PassageLosses,
    int PassageTies,
    double PassageRecallDelta,
    double PassageMrrDelta,
    double PassageNdcgDelta,
    double DocumentRecallDelta,
    double DocumentMrrDelta,
    double DocumentNdcgDelta,
    IReadOnlyList<ClassRegressionEntry> LargestRegressionsByClass);

/// <summary>
/// Pure retrieval quality scorer implementing passage and collapsed-document Recall@K, MRR, and
/// graded nDCG@K (<c>(2^grade - 1) / log2(rank + 1)</c>), strict out-of-scope isolation checks, and
/// separate no-answer policy reporting.
/// </summary>
internal static class RetrievalScorer
{
    internal const string MacroAveragingRule = "macro_over_answerable_queries";
    private const double TieEpsilon = 1e-12;

    internal static QueryEvaluationResult ScoreQuery(
        RetrievalEvalQuery query,
        IReadOnlyList<RetrievedHit> hits,
        int k)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(hits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);

        // 1. Scope isolation check runs over EVERY returned hit regardless of rank.
        var scopeViolations = 0;
        var hitInScope = new bool[hits.Count];
        for (var i = 0; i < hits.Count; i++)
        {
            var allowed = query.Scope is null || query.Scope.Allows(hits[i].SourceId, hits[i].DocumentId);
            hitInScope[i] = allowed;
            if (!allowed)
            {
                scopeViolations++;
            }
        }

        var accessiblePassages = query.Scope is null
            ? query.Passages
            : [.. query.Passages.Where(p => query.Scope.Allows(p.SourceId, p.DocumentId))];

        // 2. Passage view: credit highest-graded unmatched anchor per hit, breaking ties by stable
        //    anchor ID (Ordinal). Later duplicates earn zero gain and still consume their rank.
        var matchedAnchors = new HashSet<string>(StringComparer.Ordinal);
        var traces = new List<ScoredHitTrace>(hits.Count);
        var passageGradesAtRank = new List<int>(Math.Min(k, hits.Count));

        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var normalizedHitText = TextNormalizer.Normalize(hit.Text);
            RetrievalEvalPassage? bestMatch = null;

            if (hitInScope[i] && accessiblePassages.Count > 0)
            {
                foreach (var candidate in accessiblePassages)
                {
                    if (matchedAnchors.Contains(candidate.Id))
                    {
                        continue;
                    }

                    if (!string.Equals(candidate.SourceId, hit.SourceId, StringComparison.Ordinal)
                        || !string.Equals(candidate.DocumentId, hit.DocumentId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!normalizedHitText.Contains(candidate.NormalizedAnchor, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (bestMatch is null
                        || candidate.Grade > bestMatch.Grade
                        || (candidate.Grade == bestMatch.Grade
                            && string.CompareOrdinal(candidate.Id, bestMatch.Id) < 0))
                    {
                        bestMatch = candidate;
                    }
                }
            }

            var creditedGrade = 0;
            string? matchedId = null;
            if (i < k && bestMatch is not null)
            {
                matchedAnchors.Add(bestMatch.Id);
                creditedGrade = bestMatch.Grade;
                matchedId = bestMatch.Id;
            }

            if (i < k)
            {
                passageGradesAtRank.Add(creditedGrade);
            }

            traces.Add(new ScoredHitTrace(
                Rank: i + 1,
                SourceId: hit.SourceId,
                DocumentId: hit.DocumentId,
                Ordinal: hit.Ordinal,
                Score: hit.Score,
                InScope: hitInScope[i],
                MatchedAnchorId: matchedId,
                CreditedGrade: creditedGrade));
        }

        var passageIdealGrades = accessiblePassages
            .Select(p => p.Grade)
            .OrderDescending()
            .ToArray();

        var passageScores = query.Answerable
            ? ComputeMetrics(k, passageGradesAtRank, passageIdealGrades, matchedAnchors.Count)
            : EmptyMetrics(k);

        // 3. Collapsed document view: collapse hits to the FIRST occurrence of each source-qualified
        //    document and assign the highest grade among accessible passages for that document.
        var relevantDocGrades = new Dictionary<EvalDocumentKey, int>();
        foreach (var passage in accessiblePassages)
        {
            if (!relevantDocGrades.TryGetValue(passage.DocumentKey, out var existing) || passage.Grade > existing)
            {
                relevantDocGrades[passage.DocumentKey] = passage.Grade;
            }
        }

        var seenDocs = new HashSet<EvalDocumentKey>();
        var collapsedDocGrades = new List<int>(Math.Min(k, hits.Count));
        var matchedDocCount = 0;

        for (var i = 0; i < hits.Count && collapsedDocGrades.Count < k; i++)
        {
            var docKey = hits[i].DocumentKey;
            if (!seenDocs.Add(docKey))
            {
                continue;
            }

            if (hitInScope[i] && relevantDocGrades.TryGetValue(docKey, out var docGrade))
            {
                collapsedDocGrades.Add(docGrade);
                matchedDocCount++;
            }
            else
            {
                collapsedDocGrades.Add(0);
            }
        }

        var docIdealGrades = relevantDocGrades.Values
            .OrderDescending()
            .ToArray();

        var documentScores = query.Answerable
            ? ComputeMetrics(k, collapsedDocGrades, docIdealGrades, matchedDocCount)
            : EmptyMetrics(k);

        return new QueryEvaluationResult(
            QueryId: query.Id,
            QueryClass: query.QueryClass,
            Split: query.Split,
            Answerable: query.Answerable,
            IsolationPassed: scopeViolations == 0,
            ScopeViolations: scopeViolations,
            Passage: passageScores,
            Document: documentScores,
            Hits: traces);
    }

    internal static CorpusEvaluationSummary ScoreCorpus(
        string configId,
        RetrievalEvalCorpus corpus,
        IReadOnlyDictionary<string, IReadOnlyList<RetrievedHit>> hitsByQueryId,
        int k,
        NoAnswerPolicy? noAnswerPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configId);
        ArgumentNullException.ThrowIfNull(corpus);
        ArgumentNullException.ThrowIfNull(hitsByQueryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);

        var queryResults = new List<QueryEvaluationResult>(corpus.Queries.Count);
        var totalViolations = 0;

        foreach (var query in corpus.Queries)
        {
            var hits = hitsByQueryId.TryGetValue(query.Id, out var found) ? found : [];
            var scored = ScoreQuery(query, hits, k);
            totalViolations += scored.ScopeViolations;
            queryResults.Add(scored);
        }

        var overall = Aggregate("all", k, queryResults.Where(q => q.Answerable).ToList());
        var dev = Aggregate("dev", k, queryResults.Where(q => q.Answerable && q.Split == "dev").ToList());
        var heldOut = Aggregate("held_out", k, queryResults.Where(q => q.Answerable && q.Split == "held_out").ToList());
        var noAnswer = EvaluateNoAnswer(queryResults, noAnswerPolicy);

        return new CorpusEvaluationSummary(
            ConfigId: configId,
            K: k,
            TotalQueries: corpus.Queries.Count,
            AllIsolationsPassed: totalViolations == 0,
            TotalScopeViolations: totalViolations,
            Overall: overall,
            Dev: dev,
            HeldOut: heldOut,
            NoAnswer: noAnswer,
            Queries: queryResults);
    }

    internal static PairedRunComparison Compare(
        CorpusEvaluationSummary baseline,
        CorpusEvaluationSummary candidate,
        string splitFilter = "all")
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        if (baseline.K != candidate.K)
        {
            throw new InvalidOperationException(
                $"Cannot compare runs with different cutoffs ({baseline.K} vs {candidate.K}).");
        }

        var candidateById = candidate.Queries.ToDictionary(q => q.QueryId, StringComparer.Ordinal);
        var wins = 0;
        var losses = 0;
        var ties = 0;
        var count = 0;

        double pRecallDeltaSum = 0, pMrrDeltaSum = 0, pNdcgDeltaSum = 0;
        double dRecallDeltaSum = 0, dMrrDeltaSum = 0, dNdcgDeltaSum = 0;

        var worstByClass = new Dictionary<string, ClassRegressionEntry>(StringComparer.Ordinal);

        foreach (var baseQuery in baseline.Queries)
        {
            if (!baseQuery.Answerable)
            {
                continue;
            }

            if (!string.Equals(splitFilter, "all", StringComparison.Ordinal)
                && !string.Equals(baseQuery.Split, splitFilter, StringComparison.Ordinal))
            {
                continue;
            }

            if (!candidateById.TryGetValue(baseQuery.QueryId, out var candQuery))
            {
                throw new InvalidOperationException(
                    $"Candidate run '{candidate.ConfigId}' is missing query '{baseQuery.QueryId}'.");
            }

            count++;
            var ndcgDelta = candQuery.Passage.NdcgAtK - baseQuery.Passage.NdcgAtK;
            pRecallDeltaSum += candQuery.Passage.RecallAtK - baseQuery.Passage.RecallAtK;
            pMrrDeltaSum += candQuery.Passage.ReciprocalRank - baseQuery.Passage.ReciprocalRank;
            pNdcgDeltaSum += ndcgDelta;

            dRecallDeltaSum += candQuery.Document.RecallAtK - baseQuery.Document.RecallAtK;
            dMrrDeltaSum += candQuery.Document.ReciprocalRank - baseQuery.Document.ReciprocalRank;
            dNdcgDeltaSum += candQuery.Document.NdcgAtK - baseQuery.Document.NdcgAtK;

            if (ndcgDelta > TieEpsilon)
            {
                wins++;
            }
            else if (ndcgDelta < -TieEpsilon)
            {
                losses++;
                if (!worstByClass.TryGetValue(baseQuery.QueryClass, out var currentWorst)
                    || ndcgDelta < currentWorst.PassageNdcgDelta)
                {
                    worstByClass[baseQuery.QueryClass] = new ClassRegressionEntry(
                        baseQuery.QueryClass,
                        baseQuery.QueryId,
                        baseQuery.Split,
                        baseQuery.Passage.NdcgAtK,
                        candQuery.Passage.NdcgAtK,
                        ndcgDelta);
                }
            }
            else
            {
                ties++;
            }
        }

        var denom = count == 0 ? 1.0 : count;
        var regressions = worstByClass.Values
            .OrderBy(r => r.PassageNdcgDelta)
            .ThenBy(r => r.QueryClass, StringComparer.Ordinal)
            .ToList();

        return new PairedRunComparison(
            BaselineConfigId: baseline.ConfigId,
            CandidateConfigId: candidate.ConfigId,
            SplitFilter: splitFilter,
            K: baseline.K,
            ComparedAnswerableQueries: count,
            PassageWins: wins,
            PassageLosses: losses,
            PassageTies: ties,
            PassageRecallDelta: count == 0 ? 0.0 : pRecallDeltaSum / denom,
            PassageMrrDelta: count == 0 ? 0.0 : pMrrDeltaSum / denom,
            PassageNdcgDelta: count == 0 ? 0.0 : pNdcgDeltaSum / denom,
            DocumentRecallDelta: count == 0 ? 0.0 : dRecallDeltaSum / denom,
            DocumentMrrDelta: count == 0 ? 0.0 : dMrrDeltaSum / denom,
            DocumentNdcgDelta: count == 0 ? 0.0 : dNdcgDeltaSum / denom,
            LargestRegressionsByClass: regressions);
    }

    private static MetricViewScores ComputeMetrics(
        int k,
        IReadOnlyList<int> gradesAtRank,
        IReadOnlyList<int> idealGradesDescending,
        int matchedTargets)
    {
        var totalRelevant = idealGradesDescending.Count;
        if (totalRelevant == 0)
        {
            return EmptyMetrics(k);
        }

        var recall = matchedTargets / (double)totalRelevant;
        var reciprocalRank = 0.0;
        var dcg = 0.0;

        var limit = Math.Min(k, gradesAtRank.Count);
        for (var i = 0; i < limit; i++)
        {
            var grade = gradesAtRank[i];
            if (grade <= 0)
            {
                continue;
            }

            var rank = i + 1;
            if (reciprocalRank == 0.0)
            {
                reciprocalRank = 1.0 / rank;
            }

            dcg += DiscountedGain(grade, rank);
        }

        var idealLimit = Math.Min(k, idealGradesDescending.Count);
        var idcg = 0.0;
        for (var i = 0; i < idealLimit; i++)
        {
            idcg += DiscountedGain(idealGradesDescending[i], i + 1);
        }

        var ndcg = idcg > 0.0 ? dcg / idcg : 0.0;
        return new MetricViewScores(k, totalRelevant, matchedTargets, recall, reciprocalRank, dcg, idcg, ndcg);
    }

    private static double DiscountedGain(int grade, int oneBasedRank) =>
        ((1 << grade) - 1) / Math.Log2(oneBasedRank + 1.0);

    private static MetricViewScores EmptyMetrics(int k) =>
        new(k, 0, 0, 0.0, 0.0, 0.0, 0.0, 0.0);

    private static AnswerableAggregateMetrics Aggregate(
        string slice,
        int k,
        IReadOnlyList<QueryEvaluationResult> answerable)
    {
        if (answerable.Count == 0)
        {
            return new AnswerableAggregateMetrics(slice, k, MacroAveragingRule, 0, 0, 0, 0, 0, 0, 0);
        }

        var n = (double)answerable.Count;
        return new AnswerableAggregateMetrics(
            Slice: slice,
            K: k,
            AveragingRule: MacroAveragingRule,
            AnswerableQueryCount: answerable.Count,
            PassageRecallAtK: answerable.Sum(q => q.Passage.RecallAtK) / n,
            PassageMrr: answerable.Sum(q => q.Passage.ReciprocalRank) / n,
            PassageNdcgAtK: answerable.Sum(q => q.Passage.NdcgAtK) / n,
            DocumentRecallAtK: answerable.Sum(q => q.Document.RecallAtK) / n,
            DocumentMrr: answerable.Sum(q => q.Document.ReciprocalRank) / n,
            DocumentNdcgAtK: answerable.Sum(q => q.Document.NdcgAtK) / n);
    }

    private static NoAnswerEvaluationSummary EvaluateNoAnswer(
        IReadOnlyList<QueryEvaluationResult> allResults,
        NoAnswerPolicy? policy)
    {
        var noAnswerQueries = allResults.Where(q => !q.Answerable).ToList();
        var emptyCount = noAnswerQueries.Count(q => q.Hits.Count == 0);

        if (policy is null)
        {
            return new NoAnswerEvaluationSummary(
                NoAnswerQueryCount: noAnswerQueries.Count,
                EmptyResultQueryCount: emptyCount,
                DeclaredPolicyName: null,
                Threshold: null,
                AbstainedCount: null,
                FalseAnswerCount: null);
        }

        var abstained = 0;
        var falseAnswers = 0;

        foreach (var query in noAnswerQueries)
        {
            if (query.Hits.Count == 0)
            {
                abstained++;
                continue;
            }

            if (policy.Threshold is not { } threshold)
            {
                // Policy with no threshold treats any non-empty retrieval on a no-answer query as a false trigger.
                falseAnswers++;
                continue;
            }

            var topScore = query.Hits[0].Score;
            var passesThreshold = policy.Polarity == RetrievalScorePolarity.DistanceLowerIsBetter
                ? topScore <= threshold
                : topScore >= threshold;

            if (passesThreshold)
            {
                falseAnswers++;
            }
            else
            {
                abstained++;
            }
        }

        return new NoAnswerEvaluationSummary(
            NoAnswerQueryCount: noAnswerQueries.Count,
            EmptyResultQueryCount: emptyCount,
            DeclaredPolicyName: policy.Name,
            Threshold: policy.Threshold,
            AbstainedCount: abstained,
            FalseAnswerCount: falseAnswers);
    }
}
