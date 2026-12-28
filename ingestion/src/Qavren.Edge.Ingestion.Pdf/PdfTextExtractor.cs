using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qavren.Edge.Ingestion.Internal;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Qavren.Edge.Ingestion.Pdf;

/// <summary>
/// Spec 7.4's PDF extractor over PdfPig 0.1.16: page-at-a-time, stream-only, scanned-page aware,
/// with opt-in <see cref="PdfOcrMode.ScannedPages"/> recovery through <see cref="IOcrTextRecognizer"/>.
/// </summary>
/// <remarks>
/// <para>
/// Four rules are load-bearing, and <c>Qavren.Edge.Ingestion.Extractors.Tests</c> asserts each:
/// the document is ALWAYS opened through <c>PdfDocument.Open(Stream, ParsingOptions)</c> — the
/// path overload reads the whole file into a byte array first; <c>GetPages()</c> is enumerated
/// lazily and never materialised, so one page's letters are live at a time;
/// <see cref="PdfExtractorOptions.SkipMissingFonts"/> defaults on; and
/// <see cref="PdfExtractorOptions.PageBudget"/> is a between-pages watchdog rather than a timeout.
/// </para>
/// <para>
/// <c>UglyToad.PdfPig.DocumentLayoutAnalysis.Export</c> is never referenced: its exporters use
/// <c>XmlSerializer</c> and are the package's only trim hazard.
/// </para>
/// </remarks>
public sealed partial class PdfTextExtractor : IDocumentExtractor
{
    private const string PageSeparator = "\n\n";

    private static readonly string[] ExtensionList = [".pdf"];
    private static readonly string[] MediaTypeList = [IngestionMediaTypes.Pdf];

    private static readonly ContentOrderTextExtractor.Options ContentOrderOptions = new()
    {
        SeparateParagraphsWithDoubleNewline = true,
        ReplaceWhitespaceWithSpace = true,
        NegativeGapAsWhitespace = true,
    };

    // CA1848: the repo runs latest-recommended with TreatWarningsAsErrors, which rejects the ILogger
    // extension methods. LoggerMessage.Define keeps the event id and the template.
    private static readonly Action<ILogger, string, int, int, double, Exception?> LogPageBudgetExceeded =
        LoggerMessage.Define<string, int, int, double>(
            LogLevel.Warning,
            new EventId(EdgeIngestionEventIds.PageTimedOut, nameof(EdgeIngestionEventIds.PageTimedOut)),
            "Document {DocumentId}: the cumulative page budget was passed after {PagesParsed} of {PageCount} pages " +
            "({ElapsedSeconds:F1} s); the remaining pages were not parsed.");

    private readonly PdfExtractorOptions _options;
    private readonly IOcrTextRecognizer? _ocrRecognizer;
    private readonly IPdfPageRasterizer? _pageRasterizer;
    private readonly string? _recipeSettings;

    /// <summary>Creates the extractor with default <see cref="PdfExtractorOptions"/>.</summary>
    public PdfTextExtractor()
        : this(new PdfExtractorOptions(), ocrRecognizer: null, pageRasterizer: null)
    {
    }

    /// <summary>Creates the extractor with the given <paramref name="options"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public PdfTextExtractor(PdfExtractorOptions options)
        : this(options, ocrRecognizer: null, pageRasterizer: null)
    {
    }

    /// <summary>
    /// Creates the extractor with <paramref name="options"/> and optional scanned-page OCR services.
    /// </summary>
    /// <param name="options">PDF extraction options.</param>
    /// <param name="ocrRecognizer">Required when <see cref="PdfExtractorOptions.OcrMode"/> is <see cref="PdfOcrMode.ScannedPages"/>.</param>
    /// <param name="pageRasterizer">Optional page rasterizer fallback for scanned pages without extractable embedded PNG/JPEG images.</param>
    public PdfTextExtractor(
        PdfExtractorOptions options,
        IOcrTextRecognizer? ocrRecognizer,
        IPdfPageRasterizer? pageRasterizer = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.MaxOcrPixelDimension <= 0)
        {
            throw new EdgeConfigurationException(
                EdgeErrorCode.IngestionOptionsInvalid,
                "PdfExtractorOptions.MaxOcrPixelDimension must be positive.");
        }

        if (options.OcrMode == PdfOcrMode.ScannedPages && ocrRecognizer is null)
        {
            throw new EdgeConfigurationException(
                EdgeErrorCode.IngestionOptionsInvalid,
                "PdfExtractorOptions.OcrMode is set to ScannedPages, but no IOcrTextRecognizer was supplied. " +
                "Register one with AddPlatformOcr() or UseOcrRecognizer(...), or leave OcrMode set to Disabled.");
        }

        _options = options;
        _ocrRecognizer = options.OcrMode == PdfOcrMode.ScannedPages ? ocrRecognizer : null;
        _pageRasterizer = options.OcrMode == PdfOcrMode.ScannedPages ? pageRasterizer : null;
        _recipeSettings = BuildRecipeSettings(_ocrRecognizer, _pageRasterizer, options.MaxOcrPixelDimension);
    }

    /// <inheritdoc/>
    public string Id => "pdf";

    /// <inheritdoc/>
    public int Version => 1;

    /// <inheritdoc/>
    public string? RecipeSettings => _recipeSettings;

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions => ExtensionList;

    /// <inheritdoc/>
    public IReadOnlyList<string> MediaTypes => MediaTypeList;

    /// <inheritdoc/>
    public bool CanExtract(DocumentSourceItem item) => item is not null;

    /// <inheritdoc/>
    public async ValueTask<ExtractedDocument> ExtractAsync(
        DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(context);

        var stream = await SourceStream
            .OpenSeekableAsync(item, context.Options, context.SourceId, cancellationToken)
            .ConfigureAwait(false);

        await using (stream.ConfigureAwait(false))
        {
            return await ExtractCoreAsync(stream, item, context, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<ExtractedDocument> ExtractCoreAsync(
        Stream stream, DocumentSourceItem item, ExtractionContext context, CancellationToken cancellationToken)
    {
        var parsing = new ParsingOptions
        {
            UseLenientParsing = _options.UseLenientParsing,
            SkipMissingFonts = _options.SkipMissingFonts,
            UseActualText = _options.UseActualText,
            MaxStackDepth = _options.MaxStackDepth,
            ClipPaths = false,
        };
        parsing.Passwords.AddRange(_options.Passwords);

        PdfDocument document;
        try
        {
            // The Stream overload wraps a seekable stream in StreamInputBytes and does not buffer.
            document = PdfDocument.Open(stream, parsing);
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw Fault(
                EdgeErrorCode.DocumentEncrypted,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Document '{0}' is encrypted and none of the {1} configured password(s) opened it.",
                    item.DocumentId,
                    _options.Passwords.Count),
                ex,
                item,
                context,
                "Add the document's password to PdfExtractorOptions.Passwords, or exclude the file from the source.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            throw Malformed(item, context, ex, "PdfPig could not open it");
        }

        using (document)
        {
            var pageCount = document.NumberOfPages;
            var text = new StringBuilder();
            var blocks = new List<DocumentBlock>();
            var anyTextLayer = false;
            var pagesParsed = 0;
            var stopwatch = Stopwatch.StartNew();

            try
            {
                // GetPages() is lazy and stays lazy: no ToList(), one page's letters live at a time.
                foreach (var page in document.GetPages())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    anyTextLayer |= await AppendPageAsync(
                            stream, page, text, blocks, context.Options.NormalizeText, item, context, cancellationToken)
                        .ConfigureAwait(false);
                    pagesParsed++;

                    // The between-pages watchdog (spec 7.4): cumulative, checked at the boundary,
                    // never mid-page. Every page already parsed is kept; the rest are not started.
                    if (pagesParsed < pageCount && stopwatch.Elapsed > _options.PageBudget)
                    {
                        LogPageBudgetExceeded(
                            context.Logger, item.DocumentId, pagesParsed, pageCount, stopwatch.Elapsed.TotalSeconds, null);

                        throw new EdgeExtractionException(
                            EdgeErrorCode.DocumentPageBudgetExceeded,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Document '{0}' passed the cumulative page budget of {1} after {2} of {3} pages; page {2} was " +
                                "the last one parsed.",
                                item.DocumentId,
                                _options.PageBudget,
                                pagesParsed,
                                pageCount))
                        {
                            ExtractorName = Id,
                            SourceId = context.SourceId,
                            DocumentId = item.DocumentId,
                            PageNumber = pagesParsed,
                            Remediation =
                                "Raise PdfExtractorOptions.PageBudget for this corpus, or split the document. The budget is " +
                                "checked between pages only; a single page that never returns cannot be interrupted in-process.",
                        };
                    }
                }
            }
            catch (EdgeIngestionException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                throw Malformed(
                    item,
                    context,
                    ex,
                    string.Format(CultureInfo.InvariantCulture, "PdfPig failed on page {0}", pagesParsed + 1));
            }

            return new ExtractedDocument(
                item.DocumentId,
                Id,
                Version,
                string.IsNullOrEmpty(item.MediaType) ? IngestionMediaTypes.Pdf : item.MediaType,
                text.ToString(),
                blocks,
                Metadata(document),
                PageCount: pageCount,
                HasTextLayer: anyTextLayer);
        }
    }

    private async ValueTask<bool> AppendPageAsync(
        Stream pdfStream,
        Page page,
        StringBuilder text,
        List<DocumentBlock> blocks,
        bool normalize,
        DocumentSourceItem item,
        ExtractionContext context,
        CancellationToken cancellationToken)
    {
        string pageText;
        if (page.Letters.Count == 0)
        {
            if (_ocrRecognizer is null)
            {
                // Scanned pages are an outcome, not an error when OcrMode is Disabled.
                return false;
            }

            pageText = await ExtractScannedPageOcrAsync(pdfStream, page, item, context, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(pageText))
            {
                return false;
            }
        }
        else
        {
            pageText = _options.ReadingOrder == PdfReadingOrderMode.Layout
                ? LayoutText(page)
                : ContentOrderTextExtractor.GetText(page, ContentOrderOptions);

            if (_options.JoinHyphenatedLineBreaks)
            {
                pageText = HyphenatedLineBreak().Replace(pageText, string.Empty);
            }
        }

        if (normalize)
        {
            pageText = TextNormalizer.Normalize(pageText);
        }

        if (pageText.Length == 0 || string.IsNullOrWhiteSpace(pageText))
        {
            return page.Letters.Count > 0;
        }

        if (text.Length > 0)
        {
            text.Append(PageSeparator);
        }

        // Paragraph blocks split on blank lines by the rule PlainTextExtractor applies - the same
        // linked source file - with the page number stamped on every block.
        var baseOffset = text.Length;
        text.Append(pageText);
        ParagraphSplitter.Split(pageText, baseOffset, page.Number, blocks);
        return true;
    }

    private async ValueTask<string> ExtractScannedPageOcrAsync(
        Stream pdfStream,
        Page page,
        DocumentSourceItem item,
        ExtractionContext context,
        CancellationToken cancellationToken)
    {
        var recognizer = _ocrRecognizer!;
        StringBuilder? pageBuilder = null;
        var extractedAnyImage = false;

        foreach (var image in page.GetImages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (image.IsImageMask)
            {
                continue;
            }

            if (TryOpenEmbeddedImageStream(image, out var imageStream, out var imageMediaType))
            {
                extractedAnyImage = true;
                string segment;
                await using (imageStream.ConfigureAwait(false))
                {
                    segment = await InvokeRecognizerAsync(recognizer, imageStream, imageMediaType, page.Number, item, context, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(segment))
                {
                    pageBuilder ??= new StringBuilder();
                    if (pageBuilder.Length > 0)
                    {
                        pageBuilder.Append(PageSeparator);
                    }

                    pageBuilder.Append(segment);
                }
            }
        }

        if (!extractedAnyImage && _pageRasterizer is not null)
        {
            using var renderedPng = new MemoryStream();
            var savedPosition = pdfStream.Position;
            bool rendered;
            try
            {
                rendered = await _pageRasterizer
                    .TryRenderPagePngAsync(pdfStream, page.Number, _options.MaxOcrPixelDimension, renderedPng, cancellationToken)
                    .ConfigureAwait(false);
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
                        "Page rasterizer '{0}' failed on page {1} of '{2}' ({3}).",
                        _pageRasterizer.Id,
                        page.Number,
                        item.DocumentId,
                        ex.GetType().Name),
                    ex)
                {
                    ExtractorName = Id,
                    SourceId = context.SourceId,
                    DocumentId = item.DocumentId,
                    PageNumber = page.Number,
                    Remediation = "Re-save the scanned PDF with standard PNG or JPEG page images, or disable PdfExtractorOptions.OcrMode.",
                };
            }
            finally
            {
                if (pdfStream.CanSeek && pdfStream.Position != savedPosition)
                {
                    pdfStream.Seek(savedPosition, SeekOrigin.Begin);
                }
            }

            if (rendered && renderedPng.Length > 0)
            {
                renderedPng.Seek(0, SeekOrigin.Begin);
                return await InvokeRecognizerAsync(
                        recognizer, renderedPng, IngestionMediaTypes.Png, page.Number, item, context, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return pageBuilder?.ToString() ?? string.Empty;
    }

    private static bool TryOpenEmbeddedImageStream(
        IPdfImage image, out MemoryStream stream, out string mediaType)
    {
        var raw = image.RawMemory;
        var span = raw.Span;
        if (span.Length >= 3 && span[0] == 0xFF && span[1] == 0xD8 && span[2] == 0xFF)
        {
            stream = WrapReadOnlyMemory(raw);
            mediaType = IngestionMediaTypes.Jpeg;
            return true;
        }

        if (span.Length >= 8
            && span[0] == 0x89 && span[1] == 0x50 && span[2] == 0x4E && span[3] == 0x47
            && span[4] == 0x0D && span[5] == 0x0A && span[6] == 0x1A && span[7] == 0x0A)
        {
            stream = WrapReadOnlyMemory(raw);
            mediaType = IngestionMediaTypes.Png;
            return true;
        }

        if (image.TryGetPng(out var pngBytes) && pngBytes is { Length: > 0 })
        {
            stream = new MemoryStream(pngBytes, writable: false);
            mediaType = IngestionMediaTypes.Png;
            return true;
        }

        stream = null!;
        mediaType = string.Empty;
        return false;
    }

    private static MemoryStream WrapReadOnlyMemory(Memory<byte> memory) =>
        MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)memory, out var segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(memory.ToArray(), writable: false);

    private async ValueTask<string> InvokeRecognizerAsync(
        IOcrTextRecognizer recognizer,
        Stream imageStream,
        string mediaType,
        int pageNumber,
        DocumentSourceItem item,
        ExtractionContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await recognizer.RecognizeAsync(imageStream, mediaType, cancellationToken).ConfigureAwait(false)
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
                    "OCR recognizer '{0}' failed on page {1} of '{2}' ({3}).",
                    recognizer.Id,
                    pageNumber,
                    item.DocumentId,
                    ex.GetType().Name),
                ex)
            {
                ExtractorName = Id,
                SourceId = context.SourceId,
                DocumentId = item.DocumentId,
                PageNumber = pageNumber,
                Remediation = "Verify the scanned PDF page image is decodable by the registered IOcrTextRecognizer.",
            };
        }
    }

    private static string? BuildRecipeSettings(
        IOcrTextRecognizer? recognizer, IPdfPageRasterizer? rasterizer, int maxPixelDimension)
    {
        if (recognizer is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"ocr={recognizer.Id}:{recognizer.Version}");
        if (!string.IsNullOrEmpty(recognizer.RecipeSettings))
        {
            builder.Append(CultureInfo.InvariantCulture, $":{recognizer.RecipeSettings}");
        }

        if (rasterizer is not null)
        {
            builder.Append(CultureInfo.InvariantCulture, $";raster={rasterizer.Id}:{rasterizer.Version}@{maxPixelDimension}");
        }

        return builder.ToString();
    }

    /// <summary>
    /// The layout pipeline, single-threaded: its options carry a <c>MaxDegreeOfParallelism</c> that
    /// defaults to every core, which nobody wants spinning up on a phone.
    /// </summary>
    private static string LayoutText(Page page)
    {
        var words = new NearestNeighbourWordExtractor(new NearestNeighbourWordExtractor.NearestNeighbourWordExtractorOptions { MaxDegreeOfParallelism = 1 })
            .GetWords(page.Letters);
        var blocks = new DocstrumBoundingBoxes(new DocstrumBoundingBoxes.DocstrumBoundingBoxesOptions { MaxDegreeOfParallelism = 1 })
            .GetBlocks(words);
        var ordered = UnsupervisedReadingOrderDetector.Instance.Get(blocks);

        var builder = new StringBuilder();
        foreach (var block in ordered)
        {
            if (builder.Length > 0)
            {
                builder.Append(PageSeparator);
            }

            builder.Append(block.Text);
        }

        return builder.ToString();
    }

    private static Dictionary<string, string> Metadata(PdfDocument document)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        var information = document.Information;
        if (!string.IsNullOrWhiteSpace(information?.Title))
        {
            metadata["title"] = information.Title;
        }

        if (!string.IsNullOrWhiteSpace(information?.Author))
        {
            metadata["author"] = information.Author;
        }

        return metadata;
    }

    private EdgeExtractionException Malformed(
        DocumentSourceItem item, ExtractionContext context, Exception inner, string what) =>
        Fault(
            EdgeErrorCode.DocumentMalformed,
            string.Format(
                CultureInfo.InvariantCulture,
                "Document '{0}' is not a well-formed PDF: {1} ({2}).",
                item.DocumentId,
                what,
                inner.GetType().Name),
            inner,
            item,
            context,
            "The document is recorded as failed and the run continues. Re-save it from its producer, or exclude it from " +
            "the source's search pattern.");

    private EdgeExtractionException Fault(
        EdgeErrorCode code,
        string message,
        Exception inner,
        DocumentSourceItem item,
        ExtractionContext context,
        string remediation) =>
        new(code, message, inner)
        {
            ExtractorName = Id,
            SourceId = context.SourceId,
            DocumentId = item.DocumentId,
            Remediation = remediation,
        };

    /// <summary>
    /// A letter, a hyphen, a line break, then a lower-case letter: the hyphen and the break go. The
    /// break is <c>\r?\n</c> because <c>ContentOrderTextExtractor</c> writes <c>Environment.NewLine</c>,
    /// and the join runs before spec 6's normalisation so it holds with <c>NormalizeText</c> off too.
    /// </summary>
    [GeneratedRegex(@"(?<=\p{L})-\r?\n(?=\p{Ll})")]
    private static partial Regex HyphenatedLineBreak();
}
