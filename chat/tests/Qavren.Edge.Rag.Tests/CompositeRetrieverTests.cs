using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Qavren.Edge.Rag.Tests;

public class CompositeRetrieverTests
{
    [Fact]
    public async Task EnforcesPerLaneCapsPrefixesIdsAndWeightsSecondaryReferenceLane()
    {
        var ct = TestContext.Current.CancellationToken;
        var vaultLane = new DelegateRetriever("vault", (_, req, _) =>
        {
            RagSource[] rows =
            [
                new("1", "2026-04-12 Quest Lab: Ferritin 11 ng/mL") { Title = "Quest Report 2026", Score = 0.030, ScoreKind = RetrievalScoreKind.Relevance },
                new("2", "2025-03-08 Annual Physical: Ferritin 28 ng/mL") { Title = "Physical 2025", Score = 0.025, ScoreKind = RetrievalScoreKind.Relevance },
                new("3", "2024-01-19 Rheumatology Note: Oral iron started") { Title = "Rheum 2024", Score = 0.020, ScoreKind = RetrievalScoreKind.Relevance },
            ];
            return Task.FromResult<IEnumerable<RagSource>>(rows.Take(req.Top));
        });

        var glossaryLane = new DelegateRetriever("nih-medlineplus", (_, req, _) =>
        {
            RagSource[] rows =
            [
                new("1", "NIH MedlinePlus: Ferritin blood test measures stored iron.") { Title = "MedlinePlus: Ferritin", Score = 0.040, ScoreKind = RetrievalScoreKind.Relevance },
                new("2", "NIH MedlinePlus: Iron deficiency overview.") { Title = "MedlinePlus: Iron", Score = 0.035, ScoreKind = RetrievalScoreKind.Relevance },
            ];
            return Task.FromResult<IEnumerable<RagSource>>(rows.Take(req.Top));
        });

        var composite = new CompositeRetriever(
            "vault+nih",
            [
                new CompositeRetrieverLane(vaultLane, maxResults: 2, idPrefix: "vault:", scoreWeight: 1.0, required: true),
                new CompositeRetrieverLane(glossaryLane, maxResults: 2, idPrefix: "nih:", scoreWeight: 0.5, required: false),
            ]);

        var hits = await composite.RetrieveAsync("ferritin history", new RetrievalRequest { Top = 3 }, ct);

        Assert.Equal(3, hits.Count);
        Assert.Equal(["vault:1", "vault:2", "nih:1"], hits.Select(h => h.Id).ToArray());

        var ranked = RagPrompts.Rank(hits);
        Assert.Equal(["vault:1", "vault:2", "nih:1"], ranked.Select(h => h.Id).ToArray());
    }

    [Fact]
    public async Task OptionalSecondaryLaneDegradesGracefullyOnFailureWhileRequiredLaneThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        var primary = new DelegateRetriever("vault", (_, _, _) =>
            Task.FromResult<IEnumerable<RagSource>>([new RagSource("v1", "ANA 1:320") { Score = 0.03, ScoreKind = RetrievalScoreKind.Relevance }]));

        var brokenOptional = new DelegateRetriever("nih", (_, _, _) =>
            throw new InvalidOperationException("Glossary DB missing."));

        var composite = new CompositeRetriever(
            "resilient",
            [
                new CompositeRetrieverLane(primary, maxResults: 3, required: true),
                new CompositeRetrieverLane(brokenOptional, maxResults: 2, required: false),
            ]);

        var hits = await composite.RetrieveAsync("ANA", new RetrievalRequest { Top = 5 }, ct);
        Assert.Equal("v1", Assert.Single(hits).Id);

        var strictComposite = new CompositeRetriever(
            "strict",
            [new CompositeRetrieverLane(brokenOptional, required: true)]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => strictComposite.RetrieveAsync("ANA", new RetrievalRequest { Top = 5 }, ct).AsTask());
    }

    [Fact]
    public async Task AScopeReachesEveryLaneOrIsRefusedBeforeAnyLaneRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        var scope = new RetrievalScope(sourceIds: ["patient-a"]);
        var request = new RetrievalRequest { Top = 5, Scope = scope };
        var scoped = new RecordingRetriever(supportsScope: true);
        var second = new RecordingRetriever(supportsScope: true);
        var unscoped = new RecordingRetriever(supportsScope: false);

        var all = new CompositeRetriever("all", [new(scoped), new(second)]);
        Assert.True(all.SupportsScope);
        await all.RetrieveAsync("q", request, ct);
        Assert.Same(scope, Assert.Single(scoped.Requests).Scope);
        Assert.Same(scope, Assert.Single(second.Requests).Scope);

        // An optional lane swallows its own failures, so the refusal has to come from the composite.
        var mixed = new CompositeRetriever("mixed", [new(scoped), new(unscoped, required: false)]);
        Assert.False(mixed.SupportsScope);
        var error = await Assert.ThrowsAsync<EdgeRagException>(() => mixed.RetrieveAsync("q", request, ct).AsTask());
        Assert.Equal(EdgeErrorCode.RagRetrievalFailed, error.Code);
        Assert.Single(scoped.Requests);
        Assert.Empty(unscoped.Requests);
    }

    [Fact]
    public async Task SkipContinuesAcrossLanes()
    {
        var ct = TestContext.Current.CancellationToken;
        static DelegateRetriever Lane(string name, int count) => new(name, (_, req, _) =>
            Task.FromResult(Enumerable.Range(1, count).Take(req.Top).Select(i => new RagSource($"{name}{i}", "text"))));

        var composite = new CompositeRetriever("pages", [new(Lane("a", 3)), new(Lane("b", 3))]);
        var page = await composite.RetrieveAsync("q", new RetrievalRequest { Top = 2, Skip = 2 }, ct);

        Assert.Equal(["a3", "b1"], page.Select(h => h.Id));
    }

    private sealed class RecordingRetriever(bool supportsScope) : IEdgeRetriever
    {
        public List<RetrievalRequest> Requests { get; } = [];
        public string Name => "recording";
        public bool SupportsScope => supportsScope;

        public ValueTask<IReadOnlyList<RagSource>> RetrieveAsync(
            string query, RetrievalRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return ValueTask.FromResult<IReadOnlyList<RagSource>>([]);
        }
    }

    [Fact]
    public async Task AddCompositeRetrieverComposesWithExtractiveChatAndEmitsCitationsFromBothDatabases()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQavrenEdge(edge => edge
            .AddCompositeRetriever(c => c
                .AddLane(
                    _ => new DelegateRetriever("vault", (_, _, _) =>
                        Task.FromResult<IEnumerable<RagSource>>(
                        [
                            new RagSource("doc1", "TSH was 4.8 mIU/L on 2026-02-10.") { Title = "Quest Thyroid Panel", Score = 0.03, ScoreKind = RetrievalScoreKind.Relevance },
                        ])),
                    maxResults: 3,
                    idPrefix: "vault:")
                .AddLane(
                    _ => new DelegateRetriever("nih", (_, _, _) =>
                        Task.FromResult<IEnumerable<RagSource>>(
                        [
                            new RagSource("doc1", "TSH stands for thyroid-stimulating hormone (Source: NIH MedlinePlus).") { Title = "NIH MedlinePlus: TSH", Score = 0.03, ScoreKind = RetrievalScoreKind.Relevance },
                        ])),
                    maxResults: 1,
                    idPrefix: "nih:",
                    scoreWeight: 0.5))
            .AddExtractiveChat(o => o.MaxSources = 2, pipeline: chat => chat.UseRag()));

        using var provider = services.BuildServiceProvider();
        var chat = provider.GetRequiredService<IChatClient>();
        var response = await chat.GetResponseAsync("What is my TSH?", cancellationToken: ct);

        var citations = response.Messages[^1].Contents
            .SelectMany(c => c.Annotations ?? [])
            .OfType<CitationAnnotation>()
            .ToList();

        Assert.Equal(2, citations.Count);
        Assert.Contains(citations, c => c.FileId == "vault:doc1");
        Assert.Contains(citations, c => c.FileId == "nih:doc1");
    }
}
