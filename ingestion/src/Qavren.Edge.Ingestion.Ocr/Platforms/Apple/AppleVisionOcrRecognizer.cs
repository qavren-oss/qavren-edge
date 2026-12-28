using System.Globalization;
using System.Text;
using Vision;

namespace Qavren.Edge.Ingestion.Ocr;

/// <summary>On-device <see cref="IOcrTextRecognizer"/> backed by Apple's Vision framework (<c>VNRecognizeTextRequest</c>).</summary>
public sealed class AppleVisionOcrRecognizer : IOcrTextRecognizer
{
    private readonly PlatformOcrOptions _options;
    private readonly string _recipeSettings;

    /// <summary>Creates a Vision text recognizer with the given <paramref name="options"/>.</summary>
    /// <param name="options">Platform OCR settings.</param>
    public AppleVisionOcrRecognizer(PlatformOcrOptions? options = null)
    {
        _options = options ?? new PlatformOcrOptions();
        var level = _options.PreferAccurateRecognition ? "accurate" : "fast";
        var correction = _options.UseLanguageCorrection ? "corr1" : "corr0";
        var lang = string.IsNullOrWhiteSpace(_options.LanguageTag) ? "auto" : _options.LanguageTag.Trim();
        _recipeSettings = string.Create(CultureInfo.InvariantCulture, $"{level},{correction},{lang}");
    }

    /// <inheritdoc/>
    public string Id => "apple-vision";

    /// <inheritdoc/>
    public int Version => 1;

    /// <inheritdoc/>
    public string RecipeSettings => _recipeSettings;

    /// <inheritdoc/>
    public Task<string> RecognizeCoreAsync(Stream imageStream, CancellationToken cancellationToken) =>
        Task.Run(() => RecognizeSync(imageStream, cancellationToken), cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<string> RecognizeAsync(
        Stream imageStream, string mediaType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        cancellationToken.ThrowIfCancellationRequested();
        return await RecognizeCoreAsync(imageStream, cancellationToken).ConfigureAwait(false);
    }

    private string RecognizeSync(Stream imageStream, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (imageStream.CanSeek && imageStream.Position != 0)
        {
            imageStream.Seek(0, SeekOrigin.Begin);
        }

        using var data = NSData.FromStream(imageStream)
            ?? throw new InvalidOperationException("Unable to read image stream into NSData.");
        using var options = new NSDictionary();
        using var handler = new VNImageRequestHandler(data, options);
        using var request = new VNRecognizeTextRequest((_, _) => { })
        {
            RecognitionLevel = _options.PreferAccurateRecognition
                ? VNRequestTextRecognitionLevel.Accurate
                : VNRequestTextRecognitionLevel.Fast,
            UsesLanguageCorrection = _options.UseLanguageCorrection,
        };

        if (!string.IsNullOrWhiteSpace(_options.LanguageTag))
        {
            request.RecognitionLanguages = [_options.LanguageTag.Trim()];
        }

        var succeeded = handler.Perform([request], out var error);
        if (!succeeded || error is not null)
        {
            throw new InvalidOperationException(
                error?.LocalizedDescription ?? "Apple Vision VNImageRequestHandler failed.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var observations = request.Results;
        if (observations is null || observations.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var observation in observations)
        {
            var top = observation.TopCandidates(1);
            if (top is { Length: > 0 } && !string.IsNullOrWhiteSpace(top[0].String))
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(top[0].String);
            }
        }

        return builder.ToString();
    }
}
