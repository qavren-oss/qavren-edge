using System.Globalization;
using Qavren.Edge.Ingestion.Internal;

namespace Qavren.Edge.Ingestion;

/// <summary>Reads comma-separated records using the plain-text decoder. Preserves quoting and field text.</summary>
public sealed class CsvExtractor : IDocumentExtractor
{
    internal const string HeaderKey = "csv.header";
    private readonly bool _hasHeader;
    private readonly int _maxFieldChars;
    private readonly int _maxRecords;

    /// <summary>Creates a bounded CSV reader. Field lengths include quotes and escapes.</summary>
    /// <param name="hasHeader">Whether the first nonblank record names the columns.</param>
    /// <param name="maxFieldChars">Maximum serialized field length in UTF-16 code units.</param>
    /// <param name="maxRecords">Maximum nonblank records including the header.</param>
    public CsvExtractor(bool hasHeader, int maxFieldChars = 1_048_576, int maxRecords = 100_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFieldChars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRecords);
        _hasHeader = hasHeader;
        _maxFieldChars = maxFieldChars;
        _maxRecords = maxRecords;
    }

    /// <inheritdoc/>
    public string Id => "csv";

    /// <inheritdoc/>
    public int Version => 1;

    /// <inheritdoc/>
    public string RecipeSettings => string.Create(CultureInfo.InvariantCulture, $"{_hasHeader},{_maxFieldChars},{_maxRecords}");

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions { get; } = [".csv"];

    /// <inheritdoc/>
    public IReadOnlyList<string> MediaTypes { get; } = [IngestionMediaTypes.Csv];

    /// <inheritdoc/>
    public bool CanExtract(DocumentSourceItem item) => item is not null;

    /// <inheritdoc/>
    public async ValueTask<ExtractedDocument> ExtractAsync(
        DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = await SourceStream.OpenSeekableAsync(item, context.Options, context.SourceId, cancellationToken)
            .ConfigureAwait(false);
        string raw;
        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > context.MaxDocumentBytes)
            {
                throw TooLarge();
            }

            (raw, _, _) = await SourceStream.ReadTextAsync(stream, false, item, context.SourceId, cancellationToken)
                .ConfigureAwait(false);
        }

        var text = context.Options.NormalizeText ? TextNormalizer.Normalize(raw) : raw;
        var rows = ReadRows(text, cancellationToken);
        return new ExtractedDocument(item.DocumentId, Id, Version, IngestionMediaTypes.Csv, text, rows,
            new Dictionary<string, string>(StringComparer.Ordinal) { [HeaderKey] = _hasHeader ? "1" : "0" });
    }

    private List<DocumentBlock> ReadRows(string text, CancellationToken ct)
    {
        var rows = new List<DocumentBlock>();
        var start = 0;
        var field = 0;
        var quoted = false;
        var closed = false;
        for (var pos = 0; pos <= text.Length; pos++)
        {
            if ((pos & 4095) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (pos - field > _maxFieldChars)
            {
                throw TooLarge();
            }

            var end = pos == text.Length;
            var ch = end ? '\n' : text[pos];
            if (quoted)
            {
                if (end)
                {
                    throw Malformed();
                }

                if (ch == '"')
                {
                    if (pos + 1 < text.Length && text[pos + 1] == '"')
                    {
                        pos++;
                    }
                    else
                    {
                        quoted = false;
                        closed = true;
                    }
                }

                continue;
            }

            if (ch is ',' or '\r' or '\n')
            {
                if (ch != ',')
                {
                    if (!text.AsSpan(start, pos - start).IsWhiteSpace())
                    {
                        if (rows.Count == _maxRecords)
                        {
                            throw TooLarge();
                        }

                        rows.Add(new DocumentBlock(DocumentBlockKind.TableRow, start, pos));
                    }

                    start = pos + 1;
                }

                field = pos + 1;
                closed = false;
            }
            else if (ch == '"' && pos == field)
            {
                quoted = true;
            }
            else if (closed || ch == '"')
            {
                throw Malformed();
            }
        }

        return rows;
    }

    private EdgeExtractionException TooLarge() =>
        new(EdgeErrorCode.IngestionDocumentTooLarge, "CSV document, field or record count exceeds its configured limit.")
        { ExtractorName = Id };

    private EdgeExtractionException Malformed() =>
        new(EdgeErrorCode.DocumentMalformed, "Malformed CSV quoting.") { ExtractorName = Id };
}
