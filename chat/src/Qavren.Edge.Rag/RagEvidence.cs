namespace Qavren.Edge.Rag;

/// <summary>Outcome of retrieval for one answer, before context formatting.</summary>
public enum RagRetrievalOutcome
{
    /// <summary>Policy bypassed retrieval.</summary>
    Skipped,
    /// <summary>Retrieval failed and the turn continued without sources.</summary>
    Failed,
    /// <summary>No sources matched.</summary>
    Empty,
    /// <summary>Retrieval returned at least one source.</summary>
    Succeeded,
}

/// <summary>Lexical resolution of bracketed ordinal markers in the completed answer.</summary>
public enum RagCitationStatus
{
    /// <summary>No included sources were available for matching.</summary>
    Unprocessed,
    /// <summary>Citation parsing was disabled for this answer.</summary>
    Disabled,
    /// <summary>Parsing found no markers.</summary>
    NoMarkers,
    /// <summary>Every marker referenced an included source.</summary>
    Resolved,
    /// <summary>Only some markers referenced included sources.</summary>
    PartiallyResolved,
    /// <summary>None of the markers referenced included sources.</summary>
    Unresolved,
}

/// <summary>Whether claims were checked against the evidence.</summary>
public enum RagVerificationStatus
{
    /// <summary>No semantic check was performed.</summary>
    NotRun,
}

/// <summary>Per-answer retrieval and citation facts. A resolved marker does not establish truth.</summary>
/// <param name="Retrieval">Outcome of this turn's retrieval.</param>
/// <param name="RetrievedCount">Number of hits before context formatting.</param>
/// <param name="IncludedCount">Number of sources retained after formatting and budget limits.</param>
/// <param name="ContextAttached">Whether a nonempty context message was injected.</param>
/// <param name="CitationStatus">Whether and how markers resolved.</param>
/// <param name="ResolvedMarkers">Marker occurrences matching an included ordinal, including repeats.</param>
/// <param name="UnresolvedMarkers">Marker occurrences without a matching ordinal, including overflow.</param>
public sealed record RagEvidence(
    RagRetrievalOutcome Retrieval,
    int RetrievedCount,
    int IncludedCount,
    bool ContextAttached,
    RagCitationStatus CitationStatus,
    int ResolvedMarkers,
    int UnresolvedMarkers)
{
    /// <summary>Semantic verification is currently unavailable.</summary>
    public RagVerificationStatus Verification { get; } = RagVerificationStatus.NotRun;
}
