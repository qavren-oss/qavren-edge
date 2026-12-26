using System.Diagnostics;
using Microsoft.Extensions.AI;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Onnx;

namespace Qavren.Edge.Sample.Pages;

/// <summary>
/// Spec 18: pick a preset, show determinate provisioning progress, embed a string, show
/// dimensions, elapsed time, the execution provider accepted and the ones skipped with their
/// reasons - the point being that <see cref="ExecutionProviderAttempt.Failure"/> becomes visible to
/// a human instead of living only in a log line.
/// </summary>
public partial class EmbeddingsPage : ContentPage
{
    private readonly IServiceProvider _services;
    private CancellationTokenSource? _operation;
    private readonly IOnnxSessionHost _sessionHost;

    public EmbeddingsPage(IServiceProvider services, IOnnxSessionHost sessionHost)
    {
        InitializeComponent();
        _services = services;
        _sessionHost = sessionHost;

        PresetPicker.ItemsSource = EmbeddingPresets.All.Select(p => p.Id).ToArray();
        PresetPicker.SelectedIndex = 0;
    }

    /// <summary>
    /// Only <see cref="EmbeddingPresets.MiniLmL6V2Int8"/> is registered UNKEYED - that is the one
    /// <c>AddVectorStore</c> resolves for the Search page's notes (spec 4.3). The other three are
    /// registered under their own <see cref="EmbeddingPreset.Id"/> purely so this page can demo
    /// picking between presets without touching what the Search page embeds with.
    /// </summary>
    private IEmbeddingGenerator<string, Embedding<float>> ResolveGenerator(EmbeddingPreset preset) =>
        ReferenceEquals(preset, EmbeddingPresets.MiniLmL6V2Int8)
            ? _services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()
            : _services.GetRequiredKeyedService<IEmbeddingGenerator<string, Embedding<float>>>(preset.Id);

    internal static async Task OfferProvisioningAsync()
    {
        if (await Shell.Current.DisplayAlertAsync("Embedding model required",
            "Open Embeddings to review the MiniLM int8 download?", "Open", "Cancel"))
        {
            await Shell.Current.GoToAsync("//EmbeddingsPage");
        }
    }

    protected override void OnDisappearing()
    {
        _operation?.Cancel();
        base.OnDisappearing();
    }

    private void OnCancel(object? sender, EventArgs e) => _operation?.Cancel();

    private async void OnEmbed(object? sender, EventArgs e)
    {
        if (PresetPicker.SelectedItem is not string presetId)
        {
            StatusLabel.Text = "Pick a preset first.";
            return;
        }

        var preset = EmbeddingPresets.ById(presetId);
        var text = string.IsNullOrWhiteSpace(InputEntry.Text) ? "a roof leak after the storm" : InputEntry.Text;

        if (_operation is not null)
        {
            return;
        }

        using var operation = new CancellationTokenSource();
        _operation = operation;
        EmbedButton.IsEnabled = PresetPicker.IsEnabled = false;
        CancelButton.IsVisible = true;
        ProvisionProgress.IsVisible = true;
        ProvisionProgress.Progress = 0;
        StatusLabel.Text = "Provisioning...";
        DimensionsLabel.Text = "-";
        ElapsedLabel.Text = "-";
        AcceptedLabel.Text = "-";
        SkippedList.ItemsSource = null;

        var progress = new Progress<ModelProvisioningProgress>(p =>
        {
            if (_operation != operation || operation.IsCancellationRequested)
            {
                return;
            }

            if (p.BytesTotal is { } total && total > 0)
            {
                ProvisionProgress.Progress = (double)p.BytesCompleted / total;
                StatusLabel.Text = $"Provisioning {p.RelativePath}: {p.BytesCompleted:N0} / {total:N0} bytes";
            }
            else
            {
                StatusLabel.Text = $"Provisioning {p.RelativePath}: {p.BytesCompleted:N0} bytes";
            }
        });

        try
        {
            var provisioner = ReferenceEquals(preset, EmbeddingPresets.MiniLmL6V2Int8)
                ? _services.GetRequiredService<IEmbeddingModelProvisioner>()
                : _services.GetRequiredKeyedService<IEmbeddingModelProvisioner>(preset.Id);
            var plan = provisioner.Plan();
            if (!plan.IsProvisioned)
            {
                var free = plan.FreeDiskBytes is { } bytes ? $"{bytes:N0} bytes" : "unknown";
                var details = $"{preset.Id} ({plan.Manifest.SpdxLicense})\n" +
                    $"{plan.TotalBytes:N0} bytes total, about {plan.BytesToTransfer:N0} to download.\n" +
                    $"{plan.PartialBytes:N0} partial, {plan.UnverifiedBytes:N0} unverified.\n" +
                    $"Free space {free}. Safety margin {plan.FreeDiskMarginBytes:N0} bytes.";
                if (!plan.FitsOnDisk)
                {
                    StatusLabel.Text = "Insufficient space. " + details;
                    return;
                }

                if (!await DisplayAlertAsync("Download embedding model?", details, "Approve", "Decline"))
                {
                    StatusLabel.Text = "Download declined.";
                    return;
                }

                await provisioner.ProvisionAsync(plan, progress, operation.Token);
            }

            var generator = ResolveGenerator(preset);
            var stopwatch = Stopwatch.StartNew();
            var result = await generator.GenerateAsync([text], cancellationToken: operation.Token);
            stopwatch.Stop();

            DimensionsLabel.Text = result[0].Vector.Length.ToString();
            ElapsedLabel.Text = $"{stopwatch.Elapsed.TotalMilliseconds:F1} ms";

            var info = _sessionHost.Describe(preset.Manifest.ModelId);
            if (info is not null)
            {
                AcceptedLabel.Text = info.ExecutionProviders.Accepted.ToString();
                SkippedList.ItemsSource = info.ExecutionProviders.Attempts
                    .Where(a => a.Provider != info.ExecutionProviders.Accepted)
                    .Select(a => a.Accepted
                        ? $"{a.Provider}: accepted but not chosen"
                        : $"{a.Provider}: {a.Failure ?? "rejected, no failure message"}")
                    .ToArray();

                if (SkippedList.ItemsSource is not IReadOnlyCollection<string> { Count: > 0 })
                {
                    SkippedList.ItemsSource = new[] { "(none - only one provider was tried on this platform)" };
                }
            }

            StatusLabel.Text = "Done.";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusLabel.Text = "Cancelled. Run again to resume.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StatusLabel.Text = $"Failed: {ex.Message}";
        }
        finally
        {
            _operation = null;
            EmbedButton.IsEnabled = PresetPicker.IsEnabled = true;
            CancelButton.IsVisible = false;
            ProvisionProgress.IsVisible = false;
        }
    }
}
