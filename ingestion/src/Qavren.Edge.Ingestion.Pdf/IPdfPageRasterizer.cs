namespace Qavren.Edge.Ingestion.Pdf;

/// <summary>
/// Optional platform page rasterizer consulted by <see cref="PdfTextExtractor"/> when
/// <see cref="PdfExtractorOptions.OcrMode"/> is <see cref="PdfOcrMode.ScannedPages"/> and a page with
/// no text layer carries no directly extractable PNG/JPEG image (for example CCITT fax or vector outlines).
/// </summary>
public interface IPdfPageRasterizer
{
    /// <summary>Stable rasterizer identifier; feeds the PDF extractor's recipe settings when OCR is enabled.</summary>
    string Id { get; }

    /// <summary>Positive implementation version.</summary>
    int Version { get; }

    /// <summary>
    /// Renders a 1-indexed PDF page into <paramref name="destinationPng"/> as PNG bytes scaled so its
    /// longest edge does not exceed <paramref name="maxPixelDimension"/>.
    /// </summary>
    /// <param name="pdfStream">Seekable stream over the entire PDF document. Implementations must leave it open.</param>
    /// <param name="pageNumber">1-indexed PDF page number.</param>
    /// <param name="maxPixelDimension">Maximum width or height in pixels.</param>
    /// <param name="destinationPng">Writable stream receiving the encoded PNG image.</param>
    /// <param name="cancellationToken">Cancels rendering cooperatively.</param>
    /// <returns><see langword="true"/> if the page was rendered into <paramref name="destinationPng"/>; otherwise <see langword="false"/>.</returns>
    ValueTask<bool> TryRenderPagePngAsync(
        Stream pdfStream,
        int pageNumber,
        int maxPixelDimension,
        Stream destinationPng,
        CancellationToken cancellationToken);
}
