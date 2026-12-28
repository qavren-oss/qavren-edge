namespace Qavren.Edge.Ingestion;

/// <summary>
/// Stream-based optical character recognition contract consumed by <see cref="ImageTextExtractor"/>
/// and opt-in scanned-page PDF extraction. Implementations perform on-device recognition without
/// network I/O and fold their stable identity into the per-document ingestion recipe.
/// </summary>
public interface IOcrTextRecognizer
{
    /// <summary>Stable engine identifier (for example <c>"apple-vision"</c> or <c>"windows-ocr"</c>); feeds the recipe hash.</summary>
    string Id { get; }

    /// <summary>Positive implementation version; bump when output changes for identical image bytes.</summary>
    int Version { get; }

    /// <summary>Optional non-sensitive settings fingerprint (such as language tag or recognition mode). Null for defaults.</summary>
    string? RecipeSettings => null;

    /// <summary>
    /// Recognizes text from a seekable image stream positioned at zero. Returns an empty string when
    /// the image is valid but contains no recognizable text.
    /// </summary>
    /// <param name="imageStream">A readable, seekable stream containing encoded image bytes.</param>
    /// <param name="mediaType">The image media type (for example <see cref="IngestionMediaTypes.Png"/>), or <c>"application/octet-stream"</c> when unknown.</param>
    /// <param name="cancellationToken">Cancels recognition cooperatively.</param>
    /// <returns>The recognized plain text, with lines/paragraphs separated by newlines.</returns>
    ValueTask<string> RecognizeAsync(
        Stream imageStream, string mediaType, CancellationToken cancellationToken);
}
