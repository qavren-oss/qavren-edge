using Android.Graphics;
using Android.Graphics.Pdf;
using Android.OS;
using Qavren.Edge.Ingestion.Pdf;

namespace Qavren.Edge.Ingestion.Ocr;

/// <summary><see cref="IPdfPageRasterizer"/> backed by <c>Android.Graphics.Pdf.PdfRenderer</c>.</summary>
public sealed class AndroidPdfPageRasterizer : IPdfPageRasterizer
{
    /// <inheritdoc/>
    public string Id => "android-pdfrenderer";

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

        var tempPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $".qedge-ocr-{Guid.NewGuid():N}.pdf");

        try
        {
            var tempFile = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);

            await using (tempFile.ConfigureAwait(false))
            {
                await pdfStream.CopyToAsync(tempFile, cancellationToken).ConfigureAwait(false);
            }

            using var javaFile = new Java.IO.File(tempPath);
            using var descriptor = ParcelFileDescriptor.Open(javaFile, ParcelFileMode.ReadOnly);
            if (descriptor is null)
            {
                return false;
            }

            // The open descriptor keeps the bytes readable. Unlinking now means a crash while rendering
            // cannot leave a readable copy of the document in the app's cache directory.
            File.Delete(tempPath);

            using var renderer = new PdfRenderer(descriptor);
            if (pageNumber > renderer.PageCount)
            {
                return false;
            }

            using var page = renderer.OpenPage(pageNumber - 1);
            if (page is null || page.Width <= 0 || page.Height <= 0)
            {
                return false;
            }

            var defaultScale = 2.0;
            var longest = Math.Max(page.Width, page.Height);
            var scale = Math.Min(defaultScale, (double)maxPixelDimension / longest);
            var targetWidth = Math.Max(1, (int)Math.Round(page.Width * scale));
            var targetHeight = Math.Max(1, (int)Math.Round(page.Height * scale));

            using var bitmap = Bitmap.CreateBitmap(targetWidth, targetHeight, Bitmap.Config.Argb8888!);
            using (var canvas = new Canvas(bitmap))
            {
                canvas.DrawColor(Color.White);
            }

            page.Render(bitmap, destClip: null, transform: null, PdfRenderMode.ForDisplay);
            cancellationToken.ThrowIfCancellationRequested();

            var ok = await bitmap.CompressAsync(Bitmap.CompressFormat.Png!, 100, destinationPng).ConfigureAwait(false);
            return ok;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of transient private temp slice.
            }
        }
    }
}
