using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qavren.Edge.Hosting;

namespace Qavren.Edge.Ingestion;

/// <summary>Builder extensions for on-device OCR recognizers and raster image extraction.</summary>
public static class OcrIngestionBuilderExtensions
{
    /// <summary>Registers a singleton <see cref="IOcrTextRecognizer"/> instance.</summary>
    /// <param name="builder">The Qavren.Edge builder.</param>
    /// <param name="recognizer">The OCR recognizer.</param>
    /// <returns>The builder, for chaining.</returns>
    public static EdgeBuilder UseOcrRecognizer(this EdgeBuilder builder, IOcrTextRecognizer recognizer)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(recognizer);

        builder.Services.Replace(ServiceDescriptor.Singleton(recognizer));
        return builder;
    }

    /// <summary>Registers a singleton <see cref="IOcrTextRecognizer"/> factory.</summary>
    /// <param name="builder">The Qavren.Edge builder.</param>
    /// <param name="factory">Builds the OCR recognizer from the container.</param>
    /// <returns>The builder, for chaining.</returns>
    public static EdgeBuilder UseOcrRecognizer(
        this EdgeBuilder builder, Func<IServiceProvider, IOcrTextRecognizer> factory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(factory);

        builder.Services.Replace(ServiceDescriptor.Singleton(factory));
        return builder;
    }

    /// <summary>
    /// Opts into raster image text extraction (<see cref="ImageTextExtractor"/>, Id <c>"image-ocr"</c>)
    /// using the registered <see cref="IOcrTextRecognizer"/>. Idempotent and order-independent relative
    /// to <c>AddIngestion</c> and <see cref="UseOcrRecognizer(EdgeBuilder, IOcrTextRecognizer)"/>.
    /// </summary>
    /// <param name="builder">The Qavren.Edge builder.</param>
    /// <param name="configure">Optional extension or media-type customization.</param>
    /// <returns>The builder, for chaining.</returns>
    public static EdgeBuilder AddImageOcrExtractor(
        this EdgeBuilder builder, Action<ImageExtractorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var existing = builder.Services
            .FirstOrDefault(d => d.ServiceType == typeof(ImageExtractorOptions))?
            .ImplementationInstance as ImageExtractorOptions;

        if (existing is not null)
        {
            configure?.Invoke(existing);
            return builder;
        }

        var options = new ImageExtractorOptions();
        configure?.Invoke(options);
        builder.Services.AddSingleton(options);

        return builder.AddDocumentExtractor(sp =>
        {
            var recognizer = sp.GetService<IOcrTextRecognizer>()
                ?? throw new EdgeConfigurationException(
                    EdgeErrorCode.IngestionOptionsInvalid,
                    "AddImageOcrExtractor() requires a registered IOcrTextRecognizer. Call AddPlatformOcr() " +
                    "(from Qavren.Edge.Ingestion.Ocr) or UseOcrRecognizer(...) on the EdgeBuilder.");

            return new ImageTextExtractor(recognizer, sp.GetRequiredService<ImageExtractorOptions>());
        });
    }
}
