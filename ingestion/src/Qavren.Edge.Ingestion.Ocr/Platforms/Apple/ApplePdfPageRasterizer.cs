using Qavren.Edge.Ingestion.Pdf;

namespace Qavren.Edge.Ingestion.Ocr;

/// <summary><see cref="IPdfPageRasterizer"/> backed by CoreGraphics (<c>CGPDFDocument</c>) and UIKit PNG encoding.</summary>
public sealed class ApplePdfPageRasterizer : IPdfPageRasterizer
{
    /// <inheritdoc/>
    public string Id => "apple-cgpdf";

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

        var pngBytes = await Task.Run(() => RenderSync(pdfStream, pageNumber, maxPixelDimension, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (pngBytes is null || pngBytes.Length == 0)
        {
            return false;
        }

        await destinationPng.WriteAsync(pngBytes, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static byte[]? RenderSync(Stream pdfStream, int pageNumber, int maxPixelDimension, CancellationToken cancellationToken)
    {
        if (pdfStream.CanSeek)
        {
            pdfStream.Seek(0, SeekOrigin.Begin);
        }

        using var data = NSData.FromStream(pdfStream);
        if (data is null || data.Length == 0)
        {
            return null;
        }

        using var provider = new CGDataProvider(data);
        using var document = new CGPDFDocument(provider);
        if (pageNumber > document.Pages)
        {
            return null;
        }

        using var page = document.GetPage(pageNumber);
        if (page is null)
        {
            return null;
        }

        var box = page.GetBoxRect(CGPDFBox.Media);
        if (box.Width <= 0 || box.Height <= 0)
        {
            return null;
        }

        var defaultScale = 2.0;
        var longest = Math.Max((double)box.Width, (double)box.Height);
        var scale = Math.Min(defaultScale, maxPixelDimension / longest);
        var width = Math.Max(1, (int)Math.Round(box.Width * scale));
        var height = Math.Max(1, (int)Math.Round(box.Height * scale));

        cancellationToken.ThrowIfCancellationRequested();

        var format = UIGraphicsImageRendererFormat.DefaultFormat;
        format.Scale = 1.0f;
        format.Opaque = true;

        using var renderer = new UIGraphicsImageRenderer(new CGSize(width, height), format);
        using var image = renderer.CreateImage(ctx =>
        {
            var cg = ctx.CGContext;
            cg.SetFillColor(1.0f, 1.0f, 1.0f, 1.0f);
            cg.FillRect(new CGRect(0, 0, width, height));
            cg.SaveState();
            cg.TranslateCTM(0, height);
            cg.ScaleCTM((nfloat)scale, -(nfloat)scale);
            cg.TranslateCTM(-box.X, -box.Y);
            cg.DrawPDFPage(page);
            cg.RestoreState();
        });

        using var pngData = image.AsPNG();
        return pngData?.ToArray();
    }
}
