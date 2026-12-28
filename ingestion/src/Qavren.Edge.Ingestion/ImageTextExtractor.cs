using System.Globalization;
using Qavren.Edge.Ingestion.Internal;

namespace Qavren.Edge.Ingestion;

/// <summary>Configuration for <see cref="ImageTextExtractor"/>.</summary>
public sealed class ImageExtractorOptions
{
    private static readonly string[] DefaultExtensions =
        [".png", ".jpg", ".jpeg", ".webp", ".heic", ".heif", ".tif", ".tiff"];

    private static readonly string[] DefaultMediaTypes =
    [
        IngestionMediaTypes.Png,
        IngestionMediaTypes.Jpeg,
        IngestionMediaTypes.Webp,
        IngestionMediaTypes.Heic,
        IngestionMediaTypes.Heif,
        IngestionMediaTypes.Tiff,
    ];

    /// <summary>Dotted lower-case file extensions claimed by <see cref="ImageTextExtractor"/>.</summary>
    public IReadOnlyList<string> Extensions { get; set; } = DefaultExtensions;

    /// <summary>Image media types claimed by <see cref="ImageTextExtractor"/>.</summary>
    public IReadOnlyList<string> MediaTypes { get; set; } = DefaultMediaTypes;
}

/// <summary>
/// Opt-in <see cref="IDocumentExtractor"/> (Id <c>"image-ocr"</c>) that extracts text from raster
/// images through a registered <see cref="IOcrTextRecognizer"/>. Opens every source through
/// <see cref="DocumentSourceItem.OpenAsync"/> without <c>File.ReadAllBytes</c>.
/// </summary>
public sealed class ImageTextExtractor : IDocumentExtractor
{
    private readonly IOcrTextRecognizer _recognizer;
    private readonly ImageExtractorOptions _options;
    private readonly string _recipeSettings;

    /// <summary>Creates an image OCR extractor backed by <paramref name="recognizer"/>.</summary>
    /// <param name="recognizer">The on-device OCR recognizer.</param>
    /// <param name="options">Optional extension and media-type overrides.</param>
    public ImageTextExtractor(IOcrTextRecognizer recognizer, ImageExtractorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        if (string.IsNullOrWhiteSpace(recognizer.Id))
        {
            throw new ArgumentException("IOcrTextRecognizer.Id must be non-empty.", nameof(recognizer));
        }

        if (recognizer.Version <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recognizer), "IOcrTextRecognizer.Version must be positive.");
        }

        _recognizer = recognizer;
        _options = options ?? new ImageExtractorOptions();
        _recipeSettings = BuildRecipeSettings(recognizer);
    }

    /// <inheritdoc/>
    public string Id => "image-ocr";

    /// <inheritdoc/>
    public int Version => 1;

    /// <inheritdoc/>
    public string RecipeSettings => _recipeSettings;

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions => _options.Extensions;

    /// <inheritdoc/>
    public IReadOnlyList<string> MediaTypes => _options.MediaTypes;

    /// <inheritdoc/>
    public bool CanExtract(DocumentSourceItem item) => item is not null;

    /// <inheritdoc/>
    public async ValueTask<ExtractedDocument> ExtractAsync(
        DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var mediaType = string.IsNullOrWhiteSpace(item.MediaType)
            ? IngestionMediaTypes.FromExtension(item.Path ?? item.DocumentId)
            : item.MediaType;

        string rawText;
        var stream = await SourceStream
            .OpenSeekableAsync(item, context.Options, context.SourceId, cancellationToken)
            .ConfigureAwait(false);

        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > context.MaxDocumentBytes)
            {
                throw new EdgeExtractionException(
                    EdgeErrorCode.IngestionDocumentTooLarge,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Image '{0}' is {1} bytes, exceeding MaxDocumentBytes ({2}).",
                        item.DocumentId,
                        stream.Length,
                        context.MaxDocumentBytes))
                {
                    ExtractorName = Id,
                    SourceId = context.SourceId,
                    DocumentId = item.DocumentId,
                    Remediation = "Resize or compress the image before ingestion, or raise IngestionOptions.MaxDocumentBytes.",
                };
            }

            try
            {
                rawText = await _recognizer.RecognizeAsync(stream, mediaType, cancellationToken).ConfigureAwait(false)
                    ?? string.Empty;
            }
            catch (EdgeIngestionException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                throw new EdgeExtractionException(
                    EdgeErrorCode.ExtractionFailed,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "OCR failed on image '{0}' using recognizer '{1}' ({2}).",
                        item.DocumentId,
                        _recognizer.Id,
                        ex.GetType().Name),
                    ex)
                {
                    ExtractorName = Id,
                    SourceId = context.SourceId,
                    DocumentId = item.DocumentId,
                    Remediation = "Verify the file is a valid raster image supported by the registered IOcrTextRecognizer.",
                };
            }
        }

        var normalized = context.Options.NormalizeText ? TextNormalizer.Normalize(rawText) : rawText;
        var blocks = new List<DocumentBlock>();
        var hasText = !string.IsNullOrWhiteSpace(normalized);
        if (hasText)
        {
            ParagraphSplitter.Split(normalized, baseOffset: 0, pageNumber: 1, blocks);
        }
        else
        {
            normalized = string.Empty;
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ocr.recognizer"] = _recognizer.Id,
        };

        return new ExtractedDocument(
            item.DocumentId,
            Id,
            Version,
            mediaType,
            normalized,
            blocks,
            metadata,
            PageCount: 1,
            HasTextLayer: hasText);
    }

    internal static string BuildRecipeSettings(IOcrTextRecognizer recognizer)
    {
        var baseId = string.Create(CultureInfo.InvariantCulture, $"ocr={recognizer.Id}:{recognizer.Version}");
        return string.IsNullOrEmpty(recognizer.RecipeSettings)
            ? baseId
            : string.Create(CultureInfo.InvariantCulture, $"{baseId}:{recognizer.RecipeSettings}");
    }
}
