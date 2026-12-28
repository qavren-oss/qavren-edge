using Qavren.Edge.Ingestion.Pdf;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Qavren.Edge.Ingestion.Ocr;

/// <summary><see cref="IPdfPageRasterizer"/> backed by <c>Windows.Data.Pdf.PdfDocument</c>.</summary>
public sealed class WindowsPdfPageRasterizer : IPdfPageRasterizer
{
    /// <inheritdoc/>
    public string Id => "windows-pdf";

    /// <inheritdoc/>
    public int Version => 1;

    /// <inheritdoc/>
    public async ValueTask<bool> TryRenderPagePngAsync(
        Stream pdfStream,
        int pageNumber,
        int maxPixelDimension,
        Stream destinationPng,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdfStream);
        ArgumentNullException.ThrowIfNull(destinationPng);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixelDimension);
        cancellationToken.ThrowIfCancellationRequested();

        if (pageNumber <= 0)
        {
            return false;
        }

        if (pdfStream.CanSeek)
        {
            pdfStream.Seek(0, SeekOrigin.Begin);
        }

        var document = await PdfDocument.LoadFromStreamAsync(pdfStream.AsRandomAccessStream())
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        if ((uint)pageNumber > document.PageCount)
        {
            return false;
        }

        using var page = document.GetPage((uint)(pageNumber - 1));
        var size = page.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return false;
        }

        var defaultScale = 2.0;
        var longest = Math.Max(size.Width, size.Height);
        var scale = Math.Min(defaultScale, maxPixelDimension / longest);
        var targetWidth = (uint)Math.Max(1, (int)Math.Round(size.Width * scale));
        var targetHeight = (uint)Math.Max(1, (int)Math.Round(size.Height * scale));

        var renderOptions = new PdfPageRenderOptions
        {
            DestinationWidth = targetWidth,
            DestinationHeight = targetHeight,
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
        };

        using var rendered = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(rendered, renderOptions).AsTask(cancellationToken).ConfigureAwait(false);
        rendered.Seek(0);

        using var readable = rendered.AsStreamForRead();
        await readable.CopyToAsync(destinationPng, cancellationToken).ConfigureAwait(false);
        return destinationPng.Length > 0;
    }
}
