namespace Qavren.Edge.Rag;

/// <summary>
/// One lane of a <see cref="CompositeRetriever"/>, pairing an <see cref="IEdgeRetriever"/> with an
/// optional per-turn hit budget, ID prefix, score weight and fault policy.
/// </summary>
public sealed class CompositeRetrieverLane
{
    /// <summary>Creates a lane over <paramref name="retriever"/>.</summary>
    /// <param name="retriever">The underlying retriever for this lane.</param>
    /// <param name="maxResults">
    /// Maximum hits this lane may contribute to a turn, capped further by the remaining budget of
    /// <see cref="RetrievalRequest.Top"/>. Null uses the remaining turn budget.
    /// </param>
    /// <param name="idPrefix">
    /// Optional prefix prepended to each returned <see cref="RagSource.Id"/> so independent databases
    /// or collections cannot collide on primary keys or citation file IDs.
    /// </param>
    /// <param name="scoreWeight">
    /// Positive multiplier applied to <see cref="RetrievalScoreKind.Relevance"/> scores (and divisor
    /// applied to <see cref="RetrievalScoreKind.Distance"/> scores). A value below <c>1.0</c> on a
    /// secondary reference glossary ensures primary user records rank ahead under token-budget trimming.
    /// </param>
    /// <param name="required">
    /// When <see langword="true"/> (the default), a failure thrown by <paramref name="retriever"/>
    /// propagates. When <see langword="false"/>, non-cancellation failures yield zero hits from this lane.
    /// </param>
    public CompositeRetrieverLane(
        IEdgeRetriever retriever,
        int? maxResults = null,
        string? idPrefix = null,
        double scoreWeight = 1.0,
        bool required = true)
    {
        ArgumentNullException.ThrowIfNull(retriever);
        if (maxResults is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "maxResults must be positive when specified.");
        }

        if (double.IsNaN(scoreWeight) || double.IsInfinity(scoreWeight) || scoreWeight <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(scoreWeight), "scoreWeight must be a finite positive number.");
        }

        Retriever = retriever;
        MaxResults = maxResults;
        IdPrefix = idPrefix;
        ScoreWeight = scoreWeight;
        Required = required;
    }

    /// <summary>The underlying retriever for this lane.</summary>
    public IEdgeRetriever Retriever { get; }

    /// <summary>Optional per-turn cap on results contributed by this lane.</summary>
    public int? MaxResults { get; }

    /// <summary>Optional prefix prepended to each <see cref="RagSource.Id"/> from this lane.</summary>
    public string? IdPrefix { get; }

    /// <summary>Positive weight scaling this lane's scores relative to sibling lanes.</summary>
    public double ScoreWeight { get; }

    /// <summary>Whether failures from this lane abort retrieval or degrade to zero lane hits.</summary>
    public bool Required { get; }
}

/// <summary>
/// Combines two or more <see cref="IEdgeRetriever"/> lanes in order—for example pairing an encrypted
/// per-user vault with a bundled read-only reference glossary—while enforcing per-lane hit caps and
/// deduplicating source IDs.
/// </summary>
public sealed class CompositeRetriever : IEdgeRetriever
{
    private readonly CompositeRetrieverLane[] _lanes;

    /// <summary>Creates a composite retriever over <paramref name="lanes"/>.</summary>
    /// <param name="name">Stable name for logs and diagnostics.</param>
    /// <param name="lanes">Ordered lanes to query. Must contain at least one lane.</param>
    public CompositeRetriever(string name, IEnumerable<CompositeRetrieverLane> lanes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(lanes);

        var array = lanes.ToArray();
        if (array.Length == 0)
        {
            throw new ArgumentException("CompositeRetriever requires at least one lane.", nameof(lanes));
        }

        foreach (var lane in array)
        {
            if (lane is null)
            {
                throw new ArgumentException("CompositeRetriever lanes cannot contain null entries.", nameof(lanes));
            }
        }

        Name = name;
        _lanes = array;
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <summary>The ordered lanes configured on this composite retriever.</summary>
    public IReadOnlyList<CompositeRetrieverLane> Lanes => _lanes;

    /// <summary>True only when every lane enforces a scope. Otherwise a scoped request is refused.</summary>
    public bool SupportsScope => Array.TrueForAll(_lanes, lane => lane.Retriever.SupportsScope);

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<RagSource>> RetrieveAsync(
        string query, RetrievalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        // Before any lane runs: an optional lane swallows its own failures, so it cannot be the one to refuse.
        if (request.Scope is not null && !SupportsScope)
        {
            throw RetrievalScope.Invalid();
        }

        if (request.Top <= 0 || request.Scope is { IsEmpty: true })
        {
            return [];
        }

        ArgumentOutOfRangeException.ThrowIfNegative(request.Skip);

        // Lanes are read in order, so a later page is the same walk with its first results dropped.
        var wanted = checked(request.Top + request.Skip);
        var combined = new List<RagSource>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var lane in _lanes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var remaining = wanted - combined.Count;
            if (remaining <= 0)
            {
                break;
            }

            var laneTop = lane.MaxResults is { } cap ? Math.Min(cap, remaining) : remaining;
            var laneRequest = new RetrievalRequest
            {
                Top = laneTop,
                Keywords = request.Keywords,
                ScoreThreshold = request.ScoreThreshold,
                Scope = request.Scope,
            };

            IReadOnlyList<RagSource> hits;
            try
            {
                hits = await lane.Retriever.RetrieveAsync(query, laneRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!lane.Required && ex is not OperationCanceledException and not OutOfMemoryException)
            {
                continue;
            }

            if (hits is null || hits.Count == 0)
            {
                continue;
            }

            var addedFromLane = 0;
            foreach (var hit in hits)
            {
                if (addedFromLane >= laneTop)
                {
                    break;
                }

                var effectiveId = string.IsNullOrEmpty(lane.IdPrefix) ? hit.Id : string.Concat(lane.IdPrefix, hit.Id);
                if (!seenIds.Add(effectiveId))
                {
                    continue;
                }

                var adjusted = Adjust(hit, effectiveId, lane.ScoreWeight);
                combined.Add(adjusted);
                addedFromLane++;
            }
        }

        return request.Skip == 0 ? combined : [.. combined.Skip(request.Skip)];
    }

    private static RagSource Adjust(RagSource source, string effectiveId, double weight)
    {
        var sameId = ReferenceEquals(effectiveId, source.Id) || string.Equals(effectiveId, source.Id, StringComparison.Ordinal);
        if (sameId && weight == 1.0)
        {
            return source;
        }

        var adjustedScore = weight == 1.0
            ? source.Score
            : source.ScoreKind == RetrievalScoreKind.Distance
                ? source.Score / weight
                : source.Score * weight;

        return source with
        {
            Id = effectiveId,
            Score = adjustedScore,
        };
    }
}
