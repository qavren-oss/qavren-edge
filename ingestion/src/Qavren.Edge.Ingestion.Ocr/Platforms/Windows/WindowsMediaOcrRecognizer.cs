using System.Globalization;
using System.Text;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Qavren.Edge.Ingestion.Ocr;

/// <summary>On-device <see cref="IOcrTextRecognizer"/> backed by <c>Windows.Media.Ocr.OcrEngine</c>.</summary>
public sealed class WindowsMediaOcrRecognizer : IOcrTextRecognizer
{
    private readonly PlatformOcrOptions _options;
    private readonly string _recipeSettings;

    /// <summary>Creates a Windows Media OCR recognizer with the given <paramref name="options"/>.</summary>
    /// <param name="options">Platform OCR settings.</param>
    public WindowsMediaOcrRecognizer(PlatformOcrOptions? options = null)
    {
        _options = options ?? new PlatformOcrOptions();
        var lang = string.IsNullOrWhiteSpace(_options.LanguageTag) ? "profile" : _options.LanguageTag.Trim();
        _recipeSettings = string.Create(CultureInfo.InvariantCulture, $"lang={lang}");
    }

    /// <inheritdoc/>
    public string Id => "windows-ocr";

    /// <inheritdoc/>
    public int Version => 1;

    /// <inheritdoc/>
    public string RecipeSettings => _recipeSettings;

    /// <inheritdoc/>
    public async ValueTask<string> RecognizeAsync(
        Stream imageStream, string mediaType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        cancellationToken.ThrowIfCancellationRequested();

        if (imageStream.CanSeek && imageStream.Position != 0)
        {
            imageStream.Seek(0, SeekOrigin.Begin);
        }

        var engine = CreateEngine()
            ?? throw new InvalidOperationException(
                "Windows.Media.Ocr.OcrEngine could not be created for the requested language or user profile.");

        var decoder = await BitmapDecoder.CreateAsync(imageStream.AsRandomAccessStream())
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        if ((uint)bitmap.PixelWidth > OcrEngine.MaxImageDimension || (uint)bitmap.PixelHeight > OcrEngine.MaxImageDimension)
        {
            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Image dimensions ({0}x{1}) exceed Windows OcrEngine.MaxImageDimension ({2}).",
                    bitmap.PixelWidth,
                    bitmap.PixelHeight,
                    OcrEngine.MaxImageDimension));
        }

        var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
        if (result?.Lines is null || result.Lines.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var line in result.Lines)
        {
            if (!string.IsNullOrWhiteSpace(line.Text))
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(line.Text);
            }
        }

        return builder.ToString();
    }

    private OcrEngine? CreateEngine() =>
        !string.IsNullOrWhiteSpace(_options.LanguageTag)
            ? OcrEngine.TryCreateFromLanguage(new Language(_options.LanguageTag.Trim()))
            : OcrEngine.TryCreateFromUserProfileLanguages();
}
