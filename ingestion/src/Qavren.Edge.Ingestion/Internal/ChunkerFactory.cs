using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// Resolves a chunker id plus a media type to one <see cref="IChunker"/> (spec 8.2).
/// Auto recognizes Markdown and DOCX headings and CSV rows. Inapplicable heading routes fall back with event 922.
/// </summary>
internal static class ChunkerFactory
{
    private static readonly Action<ILogger, string, string, string, Exception?> LogChunkerFellBack =
        LoggerMessage.Define<string, string, string>(
            LogLevel.Debug,
            new EventId(EdgeIngestionEventIds.ChunkerFellBack, nameof(EdgeIngestionEventIds.ChunkerFellBack)),
            "Chunker '{Requested}' does not apply to media type '{MediaType}'; using '{Selected}'.");

    internal static IChunker Resolve(string? chunkerId, string? mediaType, ILogger? logger = null)
    {
        var log = logger ?? NullLogger.Instance;
        var id = string.IsNullOrWhiteSpace(chunkerId) ? ChunkerIds.Auto : chunkerId;
        // A null type asks for the explicit implementation at startup, before any item is selected.
        var isMarkdown = string.Equals(mediaType, IngestionMediaTypes.Markdown, StringComparison.OrdinalIgnoreCase);
        var isDocx = string.Equals(mediaType, IngestionMediaTypes.Docx, StringComparison.OrdinalIgnoreCase);
        var isCsv = string.Equals(mediaType, IngestionMediaTypes.Csv, StringComparison.OrdinalIgnoreCase);
        switch (id)
        {
            case ChunkerIds.Plain:
                return new PlainChunker(log);

            case ChunkerIds.TokenWindow:
                return new TokenWindowChunker(log);

            case ChunkerIds.Auto when isMarkdown:
            case ChunkerIds.MarkdownHeading when isMarkdown || mediaType is null:
                return new MarkdownHeadingChunker(log);

            case ChunkerIds.Auto when isDocx:
            case ChunkerIds.DocxHeading when isDocx || mediaType is null:
                return new MarkdownHeadingChunker(log, docx: true);

            case ChunkerIds.Auto when isCsv:
            case ChunkerIds.CsvRecord when isCsv || mediaType is null:
                return new CsvRecordChunker();

            case ChunkerIds.Auto:
            case ChunkerIds.CsvRecord:
            case ChunkerIds.MarkdownHeading:
            case ChunkerIds.DocxHeading:
                LogChunkerFellBack(log, id, mediaType ?? string.Empty, ChunkerIds.Plain, null);
                return new PlainChunker(log);

            default:
                throw new EdgeIngestionException(
                    EdgeErrorCode.IngestionOptionsInvalid,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "'{0}' is not a known chunker id. Use a built-in ID or register it with AddChunker.",
                        id))
                {
                    Remediation = "Set IngestionOptions.ChunkerId to a registered ID.",
                };
        }
    }

    /// <summary>6152 - an INPUT unit bigger than the budget, under <see cref="ChunkOverflow.Throw"/>.</summary>
    internal static EdgeChunkingException ContextTooLong(string chunkerId, int requiredTokens, int budgetTokens) =>
        new(
            EdgeErrorCode.ChunkContextTooLong,
            string.Format(
                CultureInfo.InvariantCulture,
                "Chunker '{0}' was handed a unit of {1} tokens against a frozen budget of {2}, and ChunkOverflow.Throw is configured.",
                chunkerId,
                requiredTokens,
                budgetTokens))
        {
            ChunkerId = chunkerId,
            RequiredTokens = requiredTokens,
            BudgetTokens = budgetTokens,
            Remediation = "Set ChunkOptions.Overflow to Split or Truncate, or raise the budget.",
        };
}
