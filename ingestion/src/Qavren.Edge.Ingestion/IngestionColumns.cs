using System.Text;

namespace Qavren.Edge.Ingestion;

/// <summary>
/// Every storage name as a <c>const</c>, plus the breadcrumb separator and the sanitiser that
/// makes the join/split round-trip (spec 8.3). The sanitiser lives beside the separator on
/// purpose: the round-trip is a property of the PAIR, and splitting them across two files is how
/// the two drift.
/// </summary>
public static class IngestionColumns
{
    /// <summary>The vector store's primary key column.</summary>
    public const string Key = "key";

    /// <summary>The chunk's embedding vector column.</summary>
    public const string Embedding = "embedding";

    /// <summary>The id of the <c>IngestionSource</c> the document came from.</summary>
    public const string SourceId = "source_id";

    /// <summary>The document's id within its source.</summary>
    public const string DocumentId = "document_id";

    /// <summary>The chunk's position within its document.</summary>
    public const string Ordinal = "ordinal";

    /// <summary>The chunk's text.</summary>
    public const string Text = "text";

    /// <summary>The chunk's rendered heading-path breadcrumb.</summary>
    public const string HeadingPath = "heading_path";

    /// <summary>The document's content hash, used to detect unchanged documents between runs.</summary>
    public const string ContentHash = "content_hash";

    /// <summary>The chunk's starting character offset within the document.</summary>
    public const string CharStart = "char_start";

    /// <summary>The chunk's ending character offset within the document.</summary>
    public const string CharEnd = "char_end";

    /// <summary>The chunk's token count.</summary>
    public const string TokenCount = "token_count";

    /// <summary>The page number the chunk came from, for paginated formats such as PDF.</summary>
    public const string Page = "page";

    /// <summary>The chunk's structural kind (paragraph, heading, list item, and so on).</summary>
    public const string BlockKind = "block_kind";

    /// <summary>The id of the <c>IDocumentExtractor</c> that produced the chunk.</summary>
    public const string ExtractorId = "extractor_id";

    /// <summary>The document's media type.</summary>
    public const string MediaType = "media_type";

    /// <summary>When the chunk was written, in UTC.</summary>
    public const string CreatedUtc = "created_utc";

    /// <summary>
    /// <c>" \u203A "</c> — U+203A between two spaces. Joins and splits <c>heading_path</c>;
    /// headings are sanitised against it at chunk time so the split round-trips (spec 8.3).
    /// </summary>
    public const string HeadingPathSeparator = " \u203A ";

    /// <summary>
    /// True for a name a selected metadata field cannot take: a column above, or one of SQLite's
    /// own names for the row id, which a real column of that name would hide.
    /// </summary>
    internal static bool IsReserved(string name) => name is Key or Embedding or SourceId or DocumentId or Ordinal
        or Text or HeadingPath or ContentHash or CharStart or CharEnd or TokenCount or Page or BlockKind
        or ExtractorId or MediaType or CreatedUtc or "rowid" or "oid";

    /// <summary>
    /// Makes one heading safe to join: control characters go, whitespace runs collapse to a single
    /// space, every occurrence of <see cref="HeadingPathSeparator"/> collapses to a single space,
    /// and the result is trimmed. Heading text is display text, so this is lossless in every way a
    /// reader would notice and lossy in exactly the way that would otherwise corrupt a boundary.
    /// Idempotent, and culture-invariant throughout.
    /// </summary>
    public static string SanitizeHeading(string heading)
    {
        ArgumentNullException.ThrowIfNull(heading);

        var builder = new StringBuilder(heading.Length);
        var pendingSpace = false;
        foreach (var ch in heading)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length != 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        var collapsed = builder.ToString();

        // Removing one separator can expose another - "a > > b" collapses twice - so loop to a
        // fixed point rather than making one pass and hoping.
        string previous;
        do
        {
            previous = collapsed;
            collapsed = collapsed.Replace(HeadingPathSeparator, " ", StringComparison.Ordinal);
        }
        while (!string.Equals(previous, collapsed, StringComparison.Ordinal));

        return collapsed.Trim();
    }

    /// <summary>The rendered breadcrumb for a structural path, or null when the path is empty.</summary>
    public static string? RenderBreadcrumb(IReadOnlyList<string> headingPath)
    {
        ArgumentNullException.ThrowIfNull(headingPath);

        if (headingPath.Count == 0)
        {
            return null;
        }

        return string.Join(HeadingPathSeparator, headingPath);
    }

    /// <summary>The structural path a stored breadcrumb splits back into. Empty when null.</summary>
    public static IReadOnlyList<string> SplitBreadcrumb(string? breadcrumb) =>
        string.IsNullOrEmpty(breadcrumb)
            ? []
            : breadcrumb.Split(HeadingPathSeparator, StringSplitOptions.None);
}
