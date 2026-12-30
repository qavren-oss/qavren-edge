using DeviceRunners.VisualRunners;

namespace Qavren.Edge.DeviceTests;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseVisualTestRunner(config => config
                .AddCliConfiguration()          // reads config from `dotnet test` / the DeviceRunners CLI
                .AddConsoleResultChannel()
                // Register each referenced test assembly explicitly. Project references alone do not run tests.
                .AddTestAssembly(typeof(MauiProgram).Assembly)
                .AddTestAssemblies(
                    // Chat asserts that OrtEnv is still uncreated before its first native test.
                    typeof(Qavren.Edge.Chat.Tests.ChatMemoryBudgetTests).Assembly,
                    typeof(Qavren.Edge.Core.Tests.PathsTests).Assembly,
                    typeof(Qavren.Edge.Sqlite.Tests.MigrationTests).Assembly,
                    typeof(Qavren.Edge.Onnx.Tests.HttpModelSourceTests).Assembly,
                    typeof(Qavren.Edge.Embeddings.Tests.PresetCatalogueTests).Assembly,
                    typeof(Qavren.Edge.VectorData.Tests.RrfFusionTests).Assembly,
                    typeof(Qavren.Edge.Ingestion.Tests.Runtime.ChunkDiffTests).Assembly,
                    typeof(Qavren.Edge.Ingestion.Extractors.Tests.DocxExtractorTests).Assembly)
                .AddXunit3());

        return builder.Build();
    }
}
