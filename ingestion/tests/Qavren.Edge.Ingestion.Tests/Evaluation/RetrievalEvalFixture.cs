using System.Globalization;
using System.Text;
using System.Text.Json;
using Qavren.Edge.Ingestion.Internal;

namespace Qavren.Edge.Ingestion.Tests.Evaluation;

/// <summary>A source-qualified document identifier.</summary>
internal readonly record struct EvalDocumentKey(string SourceId, string DocumentId)
{
    public override string ToString() => $"{SourceId}/{DocumentId}";
}

/// <summary>One committed document in a retrieval evaluation fixture.</summary>
internal sealed record RetrievalEvalDocument(
    string SourceId,
    string DocumentId,
    string MediaType,
    string RawText,
    string NormalizedText)
{
    public EvalDocumentKey Key => new(SourceId, DocumentId);
}

/// <summary>
/// Optional query scope. Null means unrestricted across the corpus; an explicit instance with
/// <see cref="IsEmpty"/> true (for example <c>sourceIds: []</c> or <c>documents: []</c>) authorizes
/// zero documents.
/// </summary>
internal sealed record RetrievalEvalScope(
    IReadOnlyList<string>? SourceIds,
    IReadOnlyList<EvalDocumentKey>? Documents)
{
    public bool IsEmpty =>
        (SourceIds is not null && SourceIds.Count == 0)
        || (Documents is not null && Documents.Count == 0);

    public bool Allows(string sourceId, string documentId)
    {
        if (IsEmpty)
        {
            return false;
        }

        if (SourceIds is not null && !SourceIds.Contains(sourceId, StringComparer.Ordinal))
        {
            return false;
        }

        if (Documents is not null && !Documents.Contains(new EvalDocumentKey(sourceId, documentId)))
        {
            return false;
        }

        return true;
    }
}

/// <summary>
/// A graded relevant passage resolved against <see cref="RetrievalEvalDocument.NormalizedText"/>.
/// Avoids chunk keys so labels survive chunker boundary changes.
/// </summary>
internal sealed record RetrievalEvalPassage(
    string Id,
    string SourceId,
    string DocumentId,
    int Grade,
    int StartChar,
    int EndChar,
    string NormalizedAnchor)
{
    public EvalDocumentKey DocumentKey => new(SourceId, DocumentId);
}

/// <summary>One evaluation query with split, phenomenon class, optional scope, and graded evidence.</summary>
internal sealed record RetrievalEvalQuery(
    string Id,
    string QueryClass,
    string Split,
    string Text,
    RetrievalEvalScope? Scope,
    bool Answerable,
    string Rationale,
    IReadOnlyList<RetrievalEvalPassage> Passages);

/// <summary>Validated versioned retrieval evaluation corpus.</summary>
internal sealed record RetrievalEvalCorpus(
    string Revision,
    string Rationale,
    IReadOnlyList<RetrievalEvalDocument> Documents,
    IReadOnlyList<RetrievalEvalQuery> Queries);

/// <summary>One pre-recorded candidate hit in <c>retrieval-hand-ranked.json</c>.</summary>
internal sealed record HandRankedCase(
    string Id,
    string QueryId,
    int K,
    IReadOnlyList<RetrievedHit> Hits,
    bool ExpectedIsolationPassed,
    int ExpectedScopeViolations,
    double ExpectedPassageRecall,
    double ExpectedPassageMrr,
    double ExpectedDocumentRecall,
    double ExpectedDocumentMrr);

/// <summary>Tiny model-free hand-ranked fixture.</summary>
internal sealed record HandRankedEvalFixture(
    RetrievalEvalCorpus Corpus,
    IReadOnlyList<HandRankedCase> Cases);

/// <summary>
/// Reflection-free loader and fast-fail validator for <c>fixtures/retrieval-eval.json</c> and
/// <c>fixtures/retrieval-hand-ranked.json</c>.
/// </summary>
internal static class RetrievalEvalFixture
{
    internal const string DefaultResourceName = "fixtures/retrieval-eval.json";
    internal const string HandRankedResourceName = "fixtures/retrieval-hand-ranked.json";

    internal static readonly string[] AllowedSplits = ["dev", "held_out"];

    internal static RetrievalEvalCorpus LoadDefault() =>
        LoadFromJson(ReadEmbeddedText(DefaultResourceName));

    internal static HandRankedEvalFixture LoadHandRanked()
    {
        var raw = ReadEmbeddedText(HandRankedResourceName);
        var corpus = LoadFromJson(raw);

        using var json = JsonDocument.Parse(raw);
        var queriesById = corpus.Queries.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var cases = new List<HandRankedCase>();

        if (json.RootElement.TryGetProperty("cases", out var casesElement))
        {
            if (casesElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("'cases' must be a JSON array.");
            }

            var seenCaseIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in casesElement.EnumerateArray())
            {
                var id = RequireString(item, "id", "case");
                if (!seenCaseIds.Add(id))
                {
                    throw new InvalidOperationException($"Duplicate hand-ranked case id '{id}'.");
                }

                var queryId = RequireString(item, "queryId", $"case '{id}'");
                if (!queriesById.ContainsKey(queryId))
                {
                    throw new InvalidOperationException($"Hand-ranked case '{id}' references unknown query '{queryId}'.");
                }

                var k = item.GetProperty("k").GetInt32();
                if (k <= 0)
                {
                    throw new InvalidOperationException($"Hand-ranked case '{id}' declares invalid k={k}.");
                }

                var hits = new List<RetrievedHit>();
                foreach (var hit in item.GetProperty("hits").EnumerateArray())
                {
                    hits.Add(new RetrievedHit(
                        RequireString(hit, "sourceId", $"case '{id}' hit"),
                        RequireString(hit, "documentId", $"case '{id}' hit"),
                        RequireString(hit, "text", $"case '{id}' hit"),
                        hit.TryGetProperty("ordinal", out var ord) ? ord.GetInt32() : 0,
                        hit.TryGetProperty("score", out var sc) ? sc.GetDouble() : 0.0));
                }

                cases.Add(new HandRankedCase(
                    id,
                    queryId,
                    k,
                    hits,
                    item.GetProperty("expectedIsolationPassed").GetBoolean(),
                    item.GetProperty("expectedScopeViolations").GetInt32(),
                    item.GetProperty("expectedPassageRecall").GetDouble(),
                    item.GetProperty("expectedPassageMrr").GetDouble(),
                    item.GetProperty("expectedDocumentRecall").GetDouble(),
                    item.GetProperty("expectedDocumentMrr").GetDouble()));
            }
        }

        return new HandRankedEvalFixture(corpus, cases);
    }

    internal static RetrievalEvalCorpus LoadFromJson(string jsonText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonText);

        using var json = JsonDocument.Parse(jsonText);
        var root = json.RootElement;

        var revision = RequireString(root, "revision", "fixture root");
        var rationale = RequireString(root, "rationale", "fixture root");

        if (!root.TryGetProperty("documents", out var docsElement) || docsElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Fixture must declare a 'documents' array.");
        }

        var documents = new List<RetrievalEvalDocument>();
        var docsByKey = new Dictionary<EvalDocumentKey, RetrievalEvalDocument>();
        var knownSources = new HashSet<string>(StringComparer.Ordinal);

        foreach (var element in docsElement.EnumerateArray())
        {
            var sourceId = RequireString(element, "sourceId", "document");
            var documentId = RequireString(element, "documentId", "document");
            var mediaType = RequireString(element, "mediaType", $"document '{sourceId}/{documentId}'");
            var rawText = RequireStringAllowEmpty(element, "text", $"document '{sourceId}/{documentId}'");
            if (string.IsNullOrWhiteSpace(rawText))
            {
                throw new InvalidOperationException($"Document '{sourceId}/{documentId}' has empty text.");
            }

            var normalized = TextNormalizer.Normalize(rawText);
            var doc = new RetrievalEvalDocument(sourceId, documentId, mediaType, rawText, normalized);
            if (!docsByKey.TryAdd(doc.Key, doc))
            {
                throw new InvalidOperationException($"Duplicate document key '{doc.Key}'.");
            }

            knownSources.Add(sourceId);
            documents.Add(doc);
        }

        if (documents.Count == 0)
        {
            throw new InvalidOperationException("Fixture must contain at least one document.");
        }

        if (!root.TryGetProperty("queries", out var queriesElement) || queriesElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Fixture must declare a 'queries' array.");
        }

        var queries = new List<RetrievalEvalQuery>();
        var queryIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var qElement in queriesElement.EnumerateArray())
        {
            var queryId = RequireString(qElement, "id", "query");
            if (!queryIds.Add(queryId))
            {
                throw new InvalidOperationException($"Duplicate query id '{queryId}'.");
            }

            var queryClass = RequireString(qElement, "queryClass", $"query '{queryId}'");
            var split = RequireString(qElement, "split", $"query '{queryId}'");
            if (!AllowedSplits.Contains(split, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Query '{queryId}' declares unknown split '{split}'. Expected 'dev' or 'held_out'.");
            }

            var queryText = RequireString(qElement, "text", $"query '{queryId}'");
            var answerable = qElement.TryGetProperty("answerable", out var ansProp)
                && (ansProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                ? ansProp.GetBoolean()
                : throw new InvalidOperationException($"Query '{queryId}' is missing boolean 'answerable'.");
            var queryRationale = RequireString(qElement, "rationale", $"query '{queryId}'");

            RetrievalEvalScope? scope = null;
            if (qElement.TryGetProperty("scope", out var scopeElement) && scopeElement.ValueKind != JsonValueKind.Null)
            {
                scope = ParseScope(scopeElement, queryId, knownSources, docsByKey);
            }

            if (!qElement.TryGetProperty("passages", out var passagesElement) || passagesElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Query '{queryId}' must declare a 'passages' array.");
            }

            var passages = new List<RetrievalEvalPassage>();
            var anchorIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var pElement in passagesElement.EnumerateArray())
            {
                var passageId = RequireString(pElement, "id", $"query '{queryId}' passage");
                if (!anchorIds.Add(passageId))
                {
                    throw new InvalidOperationException($"Query '{queryId}' contains duplicate passage id '{passageId}'.");
                }

                var pSourceId = RequireString(pElement, "sourceId", $"query '{queryId}' passage '{passageId}'");
                var pDocumentId = RequireString(pElement, "documentId", $"query '{queryId}' passage '{passageId}'");
                var docKey = new EvalDocumentKey(pSourceId, pDocumentId);
                if (!docsByKey.TryGetValue(docKey, out var targetDoc))
                {
                    throw new InvalidOperationException(
                        $"Query '{queryId}' passage '{passageId}' references missing document '{docKey}'.");
                }

                if (!pElement.TryGetProperty("grade", out var gradeProp) || gradeProp.ValueKind != JsonValueKind.Number)
                {
                    throw new InvalidOperationException(
                        $"Query '{queryId}' passage '{passageId}' is missing numeric 'grade'.");
                }

                var grade = gradeProp.GetInt32();
                if (grade <= 0)
                {
                    throw new InvalidOperationException(
                        $"Query '{queryId}' passage '{passageId}' declares non-positive grade {grade}.");
                }

                var resolved = ResolveAnchorAndRange(pElement, queryId, passageId, targetDoc);
                passages.Add(new RetrievalEvalPassage(
                    passageId,
                    pSourceId,
                    pDocumentId,
                    grade,
                    resolved.StartChar,
                    resolved.EndChar,
                    resolved.NormalizedAnchor));
            }

            ValidateAnswerabilityAndEvidence(queryId, answerable, scope, passages);

            queries.Add(new RetrievalEvalQuery(
                queryId,
                queryClass,
                split,
                queryText,
                scope,
                answerable,
                queryRationale,
                passages));
        }

        if (queries.Count == 0)
        {
            throw new InvalidOperationException("Fixture must contain at least one query.");
        }

        return new RetrievalEvalCorpus(revision, rationale, documents, queries);
    }

    internal static string ReadEmbeddedText(string logicalName)
    {
        var assembly = typeof(RetrievalEvalFixture).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => string.Equals(n.Replace('\\', '/'), logicalName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Resource '{logicalName}' is not embedded in {assembly.GetName().Name}.");

        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Resource '{resource}' returned a null stream.");
        using var reader = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return reader.ReadToEnd();
    }

    private static RetrievalEvalScope ParseScope(
        JsonElement scopeElement,
        string queryId,
        HashSet<string> knownSources,
        Dictionary<EvalDocumentKey, RetrievalEvalDocument> docsByKey)
    {
        if (scopeElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"Query '{queryId}' scope must be an object.");
        }

        List<string>? sourceIds = null;
        if (scopeElement.TryGetProperty("sourceIds", out var sourcesProp) && sourcesProp.ValueKind != JsonValueKind.Null)
        {
            if (sourcesProp.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Query '{queryId}' scope.sourceIds must be an array.");
            }

            sourceIds = [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in sourcesProp.EnumerateArray())
            {
                var src = item.GetString();
                if (string.IsNullOrWhiteSpace(src))
                {
                    throw new InvalidOperationException($"Query '{queryId}' scope.sourceIds contains an empty value.");
                }

                if (!knownSources.Contains(src))
                {
                    throw new InvalidOperationException(
                        $"Query '{queryId}' scope.sourceIds references unknown source '{src}'.");
                }

                if (seen.Add(src))
                {
                    sourceIds.Add(src);
                }
            }
        }

        List<EvalDocumentKey>? documents = null;
        if (scopeElement.TryGetProperty("documents", out var docsProp) && docsProp.ValueKind != JsonValueKind.Null)
        {
            if (docsProp.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Query '{queryId}' scope.documents must be an array.");
            }

            documents = [];
            var seen = new HashSet<EvalDocumentKey>();
            foreach (var item in docsProp.EnumerateArray())
            {
                var src = RequireString(item, "sourceId", $"query '{queryId}' scope.documents");
                var doc = RequireString(item, "documentId", $"query '{queryId}' scope.documents");
                var key = new EvalDocumentKey(src, doc);
                if (!docsByKey.ContainsKey(key))
                {
                    throw new InvalidOperationException(
                        $"Query '{queryId}' scope.documents references missing document '{key}'.");
                }

                if (seen.Add(key))
                {
                    documents.Add(key);
                }
            }
        }

        if (sourceIds is null && documents is null)
        {
            throw new InvalidOperationException(
                $"Query '{queryId}' declares an empty scope object without 'sourceIds' or 'documents'.");
        }

        return new RetrievalEvalScope(sourceIds, documents);
    }

    private static (int StartChar, int EndChar, string NormalizedAnchor) ResolveAnchorAndRange(
        JsonElement pElement,
        string queryId,
        string passageId,
        RetrievalEvalDocument targetDoc)
    {
        var hasStart = pElement.TryGetProperty("startChar", out var startProp) && startProp.ValueKind != JsonValueKind.Null;
        var hasEnd = pElement.TryGetProperty("endChar", out var endProp) && endProp.ValueKind != JsonValueKind.Null;
        if (hasStart != hasEnd)
        {
            throw new InvalidOperationException(
                $"Query '{queryId}' passage '{passageId}' must specify both 'startChar' and 'endChar' or neither.");
        }

        string? rawAnchor = null;
        if (pElement.TryGetProperty("anchor", out var anchorProp) && anchorProp.ValueKind != JsonValueKind.Null)
        {
            rawAnchor = anchorProp.GetString();
            if (string.IsNullOrWhiteSpace(rawAnchor))
            {
                throw new InvalidOperationException(
                    $"Query '{queryId}' passage '{passageId}' declares an empty 'anchor'.");
            }
        }

        if (!hasStart && rawAnchor is null)
        {
            throw new InvalidOperationException(
                $"Query '{queryId}' passage '{passageId}' must declare 'anchor' and/or 'startChar'/'endChar'.");
        }

        var docText = targetDoc.NormalizedText;

        if (hasStart)
        {
            var start = startProp.GetInt32();
            var end = endProp.GetInt32();
            if (start < 0 || end <= start || end > docText.Length)
            {
                throw new InvalidOperationException(string.Format(
                    CultureInfo.InvariantCulture,
                    "Query '{0}' passage '{1}' range [{2}, {3}) is invalid for document '{4}' (normalized length {5}).",
                    queryId,
                    passageId,
                    start,
                    end,
                    targetDoc.Key,
                    docText.Length));
            }

            var slice = docText[start..end];
            if (string.IsNullOrWhiteSpace(slice))
            {
                throw new InvalidOperationException(
                    $"Query '{queryId}' passage '{passageId}' range [{start}, {end}) selects whitespace only.");
            }

            if (rawAnchor is not null)
            {
                var normalizedAnchor = TextNormalizer.Normalize(rawAnchor);
                if (!string.Equals(slice, normalizedAnchor, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Query '{queryId}' passage '{passageId}' range [{start}, {end}) does not match normalized anchor.");
                }

                AssertUniqueOccurrence(docText, normalizedAnchor, queryId, passageId, targetDoc.Key);
                return (start, end, normalizedAnchor);
            }

            AssertUniqueOccurrence(docText, slice, queryId, passageId, targetDoc.Key);
            return (start, end, slice);
        }

        var anchor = TextNormalizer.Normalize(rawAnchor!);
        var index = AssertUniqueOccurrence(docText, anchor, queryId, passageId, targetDoc.Key);
        return (index, index + anchor.Length, anchor);
    }

    private static int AssertUniqueOccurrence(
        string docText,
        string normalizedAnchor,
        string queryId,
        string passageId,
        EvalDocumentKey docKey)
    {
        var first = docText.IndexOf(normalizedAnchor, StringComparison.Ordinal);
        if (first < 0)
        {
            throw new InvalidOperationException(
                $"Query '{queryId}' passage '{passageId}' anchor was not found in normalized document '{docKey}'.");
        }

        var second = docText.IndexOf(normalizedAnchor, first + 1, StringComparison.Ordinal);
        if (second >= 0)
        {
            throw new InvalidOperationException(
                $"Query '{queryId}' passage '{passageId}' anchor is ambiguous (multiple occurrences) in '{docKey}'.");
        }

        return first;
    }

    private static void ValidateAnswerabilityAndEvidence(
        string queryId,
        bool answerable,
        RetrievalEvalScope? scope,
        IReadOnlyList<RetrievalEvalPassage> passages)
    {
        if (!answerable)
        {
            if (passages.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Unanswerable query '{queryId}' must not declare relevant passages.");
            }

            return;
        }

        if (passages.Count == 0)
        {
            throw new InvalidOperationException(
                $"Answerable query '{queryId}' declares zero relevant passages.");
        }

        var accessible = scope is null
            ? passages.Count
            : passages.Count(p => scope.Allows(p.SourceId, p.DocumentId));

        if (accessible == 0)
        {
            throw new InvalidOperationException(
                $"Answerable query '{queryId}' has no accessible relevant passages within its declared scope.");
        }
    }

    private static string RequireString(JsonElement element, string propertyName, string context)
    {
        var value = RequireStringAllowEmpty(element, propertyName, context);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"'{propertyName}' on {context} must not be empty.");
        }

        return value;
    }

    private static string RequireStringAllowEmpty(JsonElement element, string propertyName, string context)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"Missing string property '{propertyName}' on {context}.");
        }

        return prop.GetString() ?? string.Empty;
    }
}
