using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Embeddings.Onnx;
using Qavren.Edge.Ingestion.Tests.Evaluation;
using Qavren.Edge.Ingestion.Tests.Integration;
using Qavren.Edge.Onnx;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Tier3;

public sealed class NomicStudyTests
{
    private static string? DirectoryPath => Environment.GetEnvironmentVariable("QAVREN_EDGE_NOMIC_MODEL_DIR");
    public static bool Enabled => Tier3Available.Yes && DirectoryPath is { Length: > 0 } directory
        && File.Exists(Path.Combine(directory, "nomic-reference.json"));

    private static RetrievalEvalConfigSpec Study(bool reduced, EvalSearchMode mode) =>
        // The reference BERT pre-tokenizer isolates underscores. Control only the two task prefixes.
        new($"nomic-{(reduced ? 512 : 768)}-{mode}", EmbeddingPresets.NomicEmbedTextV15Int8 with
        {
            DocumentPrefix = "search _ document: ",
            QueryPrefix = "search _ query: ",
        }, DirectoryPath, ChunkerIds.MarkdownHeading, mode, StudyNomic512: reduced);

    [Theory(Skip = "Nomic assets not staged", SkipUnless = nameof(Enabled))]
    [InlineData(false)]
    [InlineData(true)]
    public Task Matches_independent_vectors_for_both_prefixes(bool reduced) =>
        CompareAsync(Study(reduced, EvalSearchMode.Vector));

    // Explicit migration gate. The existing prefix tokenization differs from the pinned tokenizer.
    [Fact(Explicit = true, Skip = "Nomic assets not staged", SkipUnless = nameof(Enabled))]
    public Task Shipping_preset_matches_reference() =>
        CompareAsync(Study(false, EvalSearchMode.Vector) with { Preset = EmbeddingPresets.NomicEmbedTextV15Int8 });

    private static async Task CompareAsync(RetrievalEvalConfigSpec spec)
    {
        var token = TestContext.Current.CancellationToken;
        var root = IntegrationHost.NewRoot();
        try
        {
            using var data = JsonDocument.Parse(await File.ReadAllBytesAsync(
                Path.Combine(DirectoryPath!, "nomic-reference.json"), token).ConfigureAwait(false));
            Assert.Equal("1.30.0", data.RootElement.GetProperty("versions").GetProperty("ort").GetString());
            var preset = EmbeddingPresets.NomicEmbedTextV15Int8;
            Assert.Equal(preset.Manifest.HuggingFaceRevision, data.RootElement.GetProperty("revision").GetString());
            var appPaths = new StudyPaths(root);
            var paths = new DefaultEdgeModelPaths(appPaths);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IEdgePaths>(appPaths);
            services.AddQavrenEdge(edge => spec.RegisterModel(edge.UseModelPaths(paths), paths));
            var sp = services.BuildServiceProvider();
            await using var scope = sp.ConfigureAwait(false);
            var doc = sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var rows = data.RootElement.GetProperty("vectors");
            Assert.Equal(["document", "query", "document", "query"],
                rows.EnumerateArray().Select(row => row.GetProperty("kind").GetString()));
            var distances = new List<double>();
            foreach (var row in rows.EnumerateArray())
            {
                var generator = row.GetProperty("kind").GetString() == "query"
                    ? (IEmbeddingGenerator<string, Embedding<float>>)doc.AsQueryGenerator() : doc;
                var result = await generator.GenerateAsync([row.GetProperty("text").GetString()!], cancellationToken: token).ConfigureAwait(false);
                var actual = Assert.Single(result).Vector.ToArray();
                Assert.Equal(spec.Dimensions, actual.Length);
                var expected = row.GetProperty(spec.StudyNomic512 ? "512" : "768").EnumerateArray().Select(v => v.GetDouble()).ToArray();
                var norm = Math.Sqrt(actual.Sum(x => (double)x * x));
                Assert.Equal(spec.Dimensions, expected.Length);
                Assert.InRange(Math.Abs(norm - 1), 0, 0.00001);
                var cosine = expected.Zip(actual, (x, y) => x * y).Sum() / (norm * Math.Sqrt(expected.Sum(x => x * x)));
                distances.Add(1 - cosine);
                TestContext.Current.TestOutputHelper?.WriteLine($"Width {actual.Length} cosine distance {1 - cosine:G8}");
            }

            Assert.All(distances, distance => Assert.InRange(Math.Abs(distance), 0, 0.0001));
        }
        finally
        {
            IntegrationHost.DeleteRoot(root);
        }
    }

    [Fact(Skip = "Nomic assets not staged", SkipUnless = nameof(Enabled))]
    public async Task Evaluate_staged_widths()
    {
        var token = TestContext.Current.CancellationToken;
        var selected = Environment.GetEnvironmentVariable("QAVREN_EDGE_NOMIC_CASE");
        RetrievalEvalConfigSpec[] cases =
        [
            Study(false, EvalSearchMode.Vector), Study(true, EvalSearchMode.Vector),
            Study(false, EvalSearchMode.Hybrid), Study(true, EvalSearchMode.Hybrid),
        ];
        var specs = string.IsNullOrEmpty(selected) ? cases : [cases.Single(c => c.ConfigId == selected)];
        var report = await RetrievalEvaluationRunner.RunMatrixAsync(RetrievalEvalFixture.LoadDefault(), specs, token);
        Assert.NotEmpty(report.Configurations);
        foreach (var config in report.Configurations)
        {
            Assert.NotNull(config.Summary);
            Assert.True(config.Summary.AllIsolationsPassed);
            Assert.True(config.IndexBytes > 0);
        }

        using var process = System.Diagnostics.Process.GetCurrentProcess();
        TestContext.Current.TestOutputHelper?.WriteLine($"PeakWorkingSetBytes={process.PeakWorkingSet64}");
        var path = Environment.GetEnvironmentVariable("QAVREN_EDGE_NOMIC_OUT");
        if (!string.IsNullOrWhiteSpace(path))
        {
            await File.WriteAllTextAsync(path, RetrievalEvaluationRunner.SerializeReportJson(report), token);
        }
    }

    private sealed class StudyPaths(string root) : IEdgePaths
    {
        public string Data => root;
        public string Cache => Path.Combine(root, "cache");
    }
}
