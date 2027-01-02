using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Pdf;

namespace Qavren.Edge.Ingestion.Ocr;

/// <summary>Builder extensions for OS-native OCR and scanned-PDF page rasterization.</summary>
public static class PlatformOcrBuilderExtensions
{
    /// <summary>
    /// Registers the current platform's built-in <see cref="IPdfPageRasterizer"/> (CoreGraphics on iOS and
    /// Mac Catalyst, <c>PdfRenderer</c> on Android, <c>Windows.Data.Pdf</c> on Windows) and, on Apple and
    /// Windows targets, the built-in OS <see cref="IOcrTextRecognizer"/>. Uses <c>TryAddSingleton</c> so an
    /// explicit <c>UseOcrRecognizer</c> or <c>UsePdfPageRasterizer</c> registration takes precedence.
    /// </summary>
    /// <param name="builder">The Qavren.Edge builder.</param>
    /// <param name="configure">Configures <see cref="PlatformOcrOptions"/>.</param>
    /// <returns>The builder, for chaining.</returns>
    public static EdgeBuilder AddPlatformOcr(
        this EdgeBuilder builder, Action<PlatformOcrOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var existing = builder.Services
            .FirstOrDefault(d => d.ServiceType == typeof(PlatformOcrOptions))?
            .ImplementationInstance as PlatformOcrOptions;

        if (existing is not null)
        {
            configure?.Invoke(existing);
            return builder;
        }

        var options = new PlatformOcrOptions();
        configure?.Invoke(options);
        builder.Services.AddSingleton(options);

#if IOS || MACCATALYST
        builder.Services.TryAddSingleton<IOcrTextRecognizer>(
            sp => new AppleVisionOcrRecognizer(sp.GetRequiredService<PlatformOcrOptions>()));
        builder.Services.TryAddSingleton<IPdfPageRasterizer, ApplePdfPageRasterizer>();
#elif WINDOWS
        builder.Services.TryAddSingleton<IOcrTextRecognizer>(
            sp => new WindowsMediaOcrRecognizer(sp.GetRequiredService<PlatformOcrOptions>()));
        builder.Services.TryAddSingleton<IPdfPageRasterizer, WindowsPdfPageRasterizer>();
#elif ANDROID
        builder.Services.TryAddSingleton<IPdfPageRasterizer, AndroidPdfPageRasterizer>();
#endif

        return builder;
    }
}
