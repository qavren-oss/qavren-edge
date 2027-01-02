namespace Qavren.Edge.Ingestion.Ocr;

/// <summary>Options for OS-native OCR recognizers registered by <see cref="PlatformOcrBuilderExtensions.AddPlatformOcr"/>.</summary>
public sealed class PlatformOcrOptions
{
    /// <summary>
    /// Optional BCP-47 language tag (for example <c>"en-US"</c>). When <see langword="null"/>, the OS
    /// recognizer selects its default or user-profile language set.
    /// </summary>
    public string? LanguageTag { get; set; }

    /// <summary>
    /// Requests the higher-accuracy recognition path where the OS distinguishes speed from accuracy
    /// (Apple Vision's <c>Accurate</c> level). Defaults to <see langword="true"/>.
    /// </summary>
    public bool PreferAccurateRecognition { get; set; } = true;

    /// <summary>
    /// Enables OS language-model post-correction where supported (Apple Vision's <c>UsesLanguageCorrection</c>).
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool UseLanguageCorrection { get; set; } = true;
}

/// <summary>Reports which built-in OS OCR primitives <c>Qavren.Edge.Ingestion.Ocr</c> provides on the current target platform.</summary>
public static class PlatformOcrCapabilities
{
    /// <summary>
    /// <see langword="true"/> on Apple (Vision) and Windows (<c>Windows.Media.Ocr</c>), where the OS ships
    /// an in-box offline text recognizer; <see langword="false"/> on Android, where applications supply
    /// an <see cref="IOcrTextRecognizer"/> (such as bundled ML Kit) via <c>UseOcrRecognizer</c>.
    /// </summary>
#if ANDROID
    public static bool HasBuiltInTextRecognizer => false;
#else
    public static bool HasBuiltInTextRecognizer => true;
#endif

    /// <summary><see langword="true"/> on Android, iOS, Mac Catalyst and Windows.</summary>
    public static bool HasBuiltInPdfPageRasterizer => true;
}
