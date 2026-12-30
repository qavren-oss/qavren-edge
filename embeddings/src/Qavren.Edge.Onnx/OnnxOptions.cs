using Microsoft.ML.OnnxRuntime;

namespace Qavren.Edge.Onnx;

/// <summary>
/// Process-wide ONNX Runtime settings, applied by the order-200 startup task.
/// </summary>
/// <remarks>
/// By default, ORT forwards native warnings to <c>ILogger</c> except on AOT-only iOS.
/// There the ORT logging callback needs runtime code generation, so the native sink is used.
/// <see cref="LogSeverity"/> and <see cref="LogId"/> still apply.
/// </remarks>
public sealed class OnnxOptions
{
    /// <summary>The severity floor handed to <c>EnvironmentCreationOptions.logLevel</c>.</summary>
    public OrtLoggingLevel LogSeverity { get; set; } = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING;

    /// <summary>The log id ORT stamps on its own lines.</summary>
    public string LogId { get; set; } = "qavren.edge";

    /// <summary>Bridges ORT's native logger into <c>ILogger</c> through <c>DOrtLoggingFunction</c>.</summary>
    /// <remarks>Defaults to false on AOT-only iOS because ORT cannot generate its callback there.</remarks>
    public bool BridgeNativeLogging { get; set; } =
        !OperatingSystem.IsIOS() || System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;

    /// <summary>
    /// Calls <c>SessionOptions.DisablePerSessionThreads()</c> so every session shares one process
    /// pool. Default true once more than one model is registered.
    /// </summary>
    public bool? ShareThreadPool { get; set; }

    /// <summary>
    /// Sets <c>OrtEnv.DisableDllImportResolver</c> before any ORT type is touched. Default false;
    /// the escape hatch if SP1's provider resolver ever collides with ORT's.
    /// </summary>
    public bool DisableOrtDllImportResolver { get; set; }
}
