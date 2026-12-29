namespace Qavren.Edge.Ingestion;

/// <summary>
/// One chunk before identity and embedding. <see cref="HeadingPath"/> is the STRUCTURAL array; the
/// stored column is the joined breadcrumb (spec 8.3).
/// </summary>
public sealed record ChunkDraft(
    int Ordinal,
    string Text,
    string EmbedText,
    IReadOnlyList<string> HeadingPath,
    string? Breadcrumb,
    int CharStart,
    int CharEnd,
    int TokenCount,
    DocumentBlockKind Kind,
    int Page);

/// <summary>A chunker. Synchronous by design: CPU over an in-memory string, no I/O (spec 8.2).</summary>
public interface IChunker
{
    /// <summary>Stable, ordinal ID. Custom IDs must not collide with <see cref="ChunkerIds"/>.</summary>
    string Id { get; }

    /// <summary>Positive. Bump for any output or configuration change; part of the recipe hash.</summary>
    int Version { get; }

    /// <summary>Chunk one extracted document against a frozen budget.</summary>
    IEnumerable<ChunkDraft> Chunk(
        ExtractedDocument document, ResolvedChunkOptions options, IChunkTokenizer tokenizer);
}

/// <summary>Built-in chunker IDs.</summary>
public static class ChunkerIds
{
    /// <summary>Uses a registered media route, then Markdown or DOCX headings, otherwise plain.</summary>
    public const string Auto = "auto";

    /// <summary>Sentence/paragraph-boundary chunking with no structural awareness.</summary>
    public const string Plain = "plain";

    /// <summary>Chunks along Markdown heading boundaries, building the heading-path breadcrumb as it goes.</summary>
    public const string MarkdownHeading = "markdown-heading";

    /// <summary>Splits DOCX outline headings using their literal titles.</summary>
    public const string DocxHeading = "docx-heading";

    /// <summary>Whole CSV records with optional header context.</summary>
    public const string CsvRecord = "csv-record";

    /// <summary>Fixed-size token windows with configured overlap, for text with no exploitable structure.</summary>
    public const string TokenWindow = "token-window";
}
