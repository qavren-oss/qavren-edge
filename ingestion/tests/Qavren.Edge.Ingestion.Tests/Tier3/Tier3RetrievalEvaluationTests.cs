using System.Globalization;
using System.Text;
using Qavren.Edge.Ingestion.Tests.Evaluation;
using Xunit;

namespace Qavren.Edge.Ingestion.Tests.Tier3;

/// <summary>
/// Plan 05 §3: opt-in tier-3 comparable retrieval evaluation over <c>fixtures/retrieval-eval.json</c>
/// comparing plain vs heading chunking and vector vs hybrid search on a fresh scratch database per
/// configuration, verifying zero scope violations, privacy-safe JSON artifact emission, and
/// repeatable baseline rankings across consecutive runs.
/// </summary>
public sealed class Tier3RetrievalEvaluationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact(
        Skip = "QAVREN_EDGE_TIER3 or QAVREN_EDGE_MODEL_DIR not set",
        SkipUnless = nameof(Tier3Available.WithModel),
        SkipType = typeof(Tier3Available))]
    public async Task Matrix_runs_reproducibly_twice_with_zero_scope_violations_and_emits_privacy_safe_report()
    {
        var stagedMiniLm = Tier3Available.StagedModelDirectory!;
        var stagedNomic = Environment.GetEnvironmentVariable("QAVREN_EDGE_NOMIC_MODEL_DIR");
        var corpus = RetrievalEvalFixture.LoadDefault();
        var specs = RetrievalEvaluationRunner.BuildDefaultMatrix(stagedMiniLm, stagedNomic, topK: 5);

        // Decision criterion: record the baseline twice on identical inputs and require matching
        // rankings and aggregate quality metrics before trusting feature comparisons.
        var firstRun = await RetrievalEvaluationRunner.RunMatrixAsync(corpus, specs, Token);
        var secondRun = await RetrievalEvaluationRunner.RunMatrixAsync(corpus, specs, Token);

        var completedFirst = firstRun.Configurations.Where(c => c.Status == "completed").ToList();
        var completedSecond = secondRun.Configurations.Where(c => c.Status == "completed").ToList();

        Assert.True(completedFirst.Count >= 4);
        Assert.Equal(completedFirst.Count, completedSecond.Count);
        Assert.Equal(specs.Where(s => s.SkipReason is null).Select(s => s.ConfigId),
            completedFirst.Select(c => c.ConfigId));

        for (var i = 0; i < completedFirst.Count; i++)
        {
            var left = completedFirst[i];
            var right = completedSecond[i];

            Assert.Equal(left.ConfigId, right.ConfigId);
            Assert.NotNull(left.Summary);
            Assert.NotNull(right.Summary);
            Assert.True(left.Summary!.AllIsolationsPassed, $"Scope violation in '{left.ConfigId}'.");
            Assert.Equal(0, left.Summary.TotalScopeViolations);
            var expected = specs.Single(s => s.ConfigId == left.ConfigId).Preset;
            Assert.Equal(expected.Id, left.PresetId);
            Assert.Equal(expected.Manifest.HuggingFaceRevision, left.ManifestRevision);
            Assert.Equal(expected.Dimensions, left.Dimensions);
            Assert.Matches("^[0-9a-f]{64}$", left.EmbeddingRevision ?? string.Empty);
            Assert.Matches("^[0-9a-f]{64}$", left.ModelIdentity ?? string.Empty);
            Assert.Equal(left.EmbeddingRevision, right.EmbeddingRevision);
            Assert.Equal(left.ModelIdentity, right.ModelIdentity);
            Assert.True(left.IndexBytes > 0);
            Assert.Equal(left.IndexBytes, right.IndexBytes);
            Assert.Equal(left.EmbeddedTokens, right.EmbeddedTokens);
            Assert.True(left.EmbeddedTokens > 0);
            Assert.Equal(left.RecipeHashHex, right.RecipeHashHex);

            // Exact rank and metric reproducibility across back-to-back runs on the same host.
            Assert.Equal(left.Summary.Overall.PassageRecallAtK, right.Summary!.Overall.PassageRecallAtK, 12);
            Assert.Equal(left.Summary.Overall.PassageMrr, right.Summary.Overall.PassageMrr, 12);
            Assert.Equal(left.Summary.Overall.PassageNdcgAtK, right.Summary.Overall.PassageNdcgAtK, 12);

            for (var q = 0; q < left.Summary.Queries.Count; q++)
            {
                var lq = left.Summary.Queries[q];
                var rq = right.Summary.Queries[q];
                Assert.Equal(
                    lq.Hits.Select(h => (h.SourceId, h.DocumentId, h.Ordinal)),
                    rq.Hits.Select(h => (h.SourceId, h.DocumentId, h.Ordinal)));
            }
        }

        var json = RetrievalEvaluationRunner.SerializeReportJson(firstRun);

        // Privacy gate: report must contain zero query text, zero document prose, and zero local paths.
        Assert.DoesNotContain(stagedMiniLm, json, StringComparison.OrdinalIgnoreCase);
        foreach (var query in corpus.Queries)
        {
            Assert.DoesNotContain(query.Text, json, StringComparison.Ordinal);
        }

        foreach (var doc in corpus.Documents)
        {
            var probe = doc.NormalizedText[..Math.Min(32, doc.NormalizedText.Length)];
            Assert.DoesNotContain(probe, json, StringComparison.Ordinal);
        }

        var outPath = Environment.GetEnvironmentVariable("QAVREN_EDGE_EVAL_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var directory = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(outPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), Token);
        }

        var output = TestContext.Current.TestOutputHelper;
        if (output is not null)
        {
            foreach (var cfg in completedFirst)
            {
                var ov = cfg.Summary!.Overall;
                var dev = cfg.Summary.Dev;
                var ho = cfg.Summary.HeldOut;
                output.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[{0}] chunks={1} bytes={2} cold={3:F2}ms warmMean={4:F2}ms | ALL P-nDCG@5={5:F4} P-R@5={6:F4} P-MRR={7:F4} D-nDCG@5={8:F4} | DEV P-nDCG@5={9:F4} | HO P-nDCG@5={10:F4}",
                    cfg.ConfigId,
                    cfg.IndexedChunks,
                    cfg.IndexBytes,
                    cfg.ColdQueryLatencyMs,
                    cfg.WarmMeanQueryLatencyMs,
                    ov.PassageNdcgAtK,
                    ov.PassageRecallAtK,
                    ov.PassageMrr,
                    ov.DocumentNdcgAtK,
                    dev.PassageNdcgAtK,
                    ho.PassageNdcgAtK));
            }
        }
    }
}
