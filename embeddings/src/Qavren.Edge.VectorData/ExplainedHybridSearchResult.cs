using Microsoft.Extensions.VectorData;

namespace Qavren.Edge.VectorData;

/// <summary>One lane in a reciprocal rank fusion result.</summary>
/// <param name="Rank">One-based candidate position. Null when outside this lane's candidate set.</param>
/// <param name="RawScore">Vector distance or FTS5 BM25. Lower is better within a query. Null for a missing candidate.</param>
/// <param name="Weight">Effective query weight, including zero.</param>
/// <param name="Contribution">Weight divided by the smoothing constant plus rank, or zero for a missing candidate.</param>
public readonly record struct HybridSearchLane(int? Rank, double? RawScore, double Weight, double Contribution);

/// <summary>
/// The original hybrid result and the inputs to its score. Fusion uses positions, independently
/// of raw score magnitudes. A missing keyword candidate can still contain the search term.
/// </summary>
/// <typeparam name="TRecord">The collection record type.</typeparam>
/// <param name="Result">The ordinary result with its authoritative fused score.</param>
/// <param name="Vector">Vector lane details.</param>
/// <param name="Keyword">Keyword lane details.</param>
/// <param name="RrfK">Effective smoothing constant.</param>
/// <param name="CandidateCount">Effective per-lane limit. Without keywords KNN uses top plus skip.</param>
public sealed record ExplainedHybridSearchResult<TRecord>(
    VectorSearchResult<TRecord> Result,
    HybridSearchLane Vector,
    HybridSearchLane Keyword,
    int RrfK,
    int CandidateCount) where TRecord : class;
