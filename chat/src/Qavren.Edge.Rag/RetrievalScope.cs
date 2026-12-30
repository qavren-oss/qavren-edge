using Microsoft.Extensions.AI;

namespace Qavren.Edge.Rag;

/// <summary>A document ID is unique only within its source.</summary>
public sealed record ScopedDocument(string SourceId, string DocumentId);

/// <summary>Immutable per-turn allow lists. When both are supplied their intersection applies.</summary>
public sealed class RetrievalScope
{
    /// <summary>The private ChatOptions key removed before forwarding a turn.</summary>
    public const string PropertyKey = "qavren.edge.rag.scope";

    /// <summary>Snapshot up to 128 entries in each list, using ordinal identifiers.</summary>
    /// <param name="sourceIds">Allowed source IDs, or null for no source constraint.</param>
    /// <param name="documents">Allowed source and document pairs, or null for no document constraint.</param>
    public RetrievalScope(IEnumerable<string>? sourceIds = null, IEnumerable<ScopedDocument>? documents = null)
    {
        SourceIds = Snapshot(sourceIds, Valid);
        var pairs = Snapshot(documents, d => d is not null && Valid(d.SourceId) && Valid(d.DocumentId));
        Documents = pairs is not null && SourceIds is not null
            ? Array.AsReadOnly(pairs.Where(pair => SourceIds.Contains(pair.SourceId)).ToArray())
            : pairs;
    }

    /// <summary>The distinct source IDs supplied by the caller.</summary>
    public IReadOnlyList<string>? SourceIds { get; }

    /// <summary>The distinct document pairs remaining after applying the source list.</summary>
    public IReadOnlyList<ScopedDocument>? Documents { get; }

    /// <summary>An empty list or a scope with no selections authorizes no results.</summary>
    public bool IsEmpty => (SourceIds is null && Documents is null) || SourceIds?.Count == 0 || Documents?.Count == 0;

    internal static EdgeRagException Invalid() => new(EdgeErrorCode.RagRetrievalFailed,
        "The retrieval scope is missing, invalid or unsupported. Check the scope and retriever configuration.");

    private static bool Valid(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 4096 && !id.Contains('\0') && DocumentIdEncoding.IsValid(id);

    private static System.Collections.ObjectModel.ReadOnlyCollection<T>? Snapshot<T>(IEnumerable<T>? values, Func<T, bool> valid)
    {
        if (values is null)
        {
            return null;
        }

        var items = new List<T>();
        foreach (var item in values)
        {
            if (items.Count == 128 || !valid(item))
            {
                throw Invalid();
            }

            items.Add(item);
        }

        return Array.AsReadOnly(items.Distinct().ToArray());
    }
}

/// <summary>Attach a selection to one chat request.</summary>
public static class RetrievalScopeExtensions
{
    /// <summary>Sets a scope on these options. Passing null removes the scope.</summary>
    /// <param name="options">The caller's per-turn options.</param>
    /// <param name="scope">The already snapshotted selection.</param>
    /// <returns>The supplied options.</returns>
    public static ChatOptions SetRetrievalScope(this ChatOptions options, RetrievalScope? scope)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (scope is null)
        {
            options.AdditionalProperties?.Remove(RetrievalScope.PropertyKey);
        }
        else
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[RetrievalScope.PropertyKey] = scope;
        }

        return options;
    }
}
