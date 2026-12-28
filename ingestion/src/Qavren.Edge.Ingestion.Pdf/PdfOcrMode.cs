namespace Qavren.Edge.Ingestion.Pdf;

/// <summary>Controls when <see cref="PdfTextExtractor"/> invokes an <see cref="IOcrTextRecognizer"/>.</summary>
public enum PdfOcrMode
{
    /// <summary>Never invoke OCR. Pages without a text layer contribute no text (the default).</summary>
    Disabled = 0,

    /// <summary>
    /// Run OCR on pages whose text layer is empty (<c>page.Letters.Count == 0</c>), first extracting
    /// embedded raster images and falling back to an <see cref="IPdfPageRasterizer"/> when registered.
    /// </summary>
    ScannedPages = 1,
}
