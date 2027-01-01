#:sdk Microsoft.NET.Sdk.Web
#:project ../../../../chat/src/Qavren.Edge.Chat.Onnx/Qavren.Edge.Chat.Onnx.csproj
#:project ../../../../chat/src/Qavren.Edge.Rag/Qavren.Edge.Rag.csproj
#pragma warning disable CA2007, ASP0000
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Qavren.Edge;
using Qavren.Edge.Chat;
using Qavren.Edge.Hosting;
using Qavren.Edge.Onnx;
using Qavren.Edge.Rag;

if (args.Length != 3 || !int.TryParse(args[2], out var scenarioLimit) || scenarioLimit < 1)
{
    throw new ArgumentException("Usage: generate.cs <absolute-repository-root> <qwen|llama> <scenario-count>");
}

var root = Path.GetFullPath(args[0]);
var preset = args[1] switch
{
    "qwen" => ChatPresets.Qwen3_600MInt4,
    "llama" => ChatPresets.Llama32_1BInstructInt4,
    _ => throw new ArgumentException("The model must be qwen or llama.")
};
var fixturePath = Path.Combine(root, "chat", "tests", "fixtures", "answer-verification-generated.json");
var fixture = JsonSerializer.Deserialize(await File.ReadAllTextAsync(fixturePath), EvaluationJsonContext.Default.Fixture)
    ?? throw new InvalidDataException("The scenario fixture is empty.");
var work = Path.Combine(root, "artifacts", "verifier-eval-generated");
Directory.CreateDirectory(work);
var resultPath = Path.Combine(work, "answers.jsonl");
var completed = new Dictionary<string, Result>(StringComparer.Ordinal);
if (File.Exists(resultPath))
{
    var bytes = await File.ReadAllBytesAsync(resultPath);
    if (bytes.Length > 0 && bytes[^1] != (byte)'\n')
    {
        var newline = Array.LastIndexOf(bytes, (byte)'\n');
        var tail = bytes[(newline + 1)..];
        try
        {
            _ = JsonSerializer.Deserialize(tail, EvaluationJsonContext.Default.Result)
                ?? throw new JsonException("The trailing result is null.");
            await File.AppendAllTextAsync(resultPath, "\n");
            Console.Error.WriteLine("Recovered a complete final result missing its newline.");
        }
        catch (JsonException)
        {
            var backup = resultPath + $".partial-{DateTime.UtcNow.Ticks}";
            await File.WriteAllBytesAsync(backup, tail);
            await using var stream = new FileStream(resultPath, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.SetLength(newline + 1);
            Console.Error.WriteLine($"Saved the incomplete result to {backup} and removed it from the JSONL file.");
        }
    }

    foreach (var line in await File.ReadAllLinesAsync(resultPath))
    {
        var result = JsonSerializer.Deserialize(line, EvaluationJsonContext.Default.Result)
            ?? throw new InvalidDataException("A result line is empty.");
        completed.Add($"{result.ModelId}/{result.QuestionId}", result);
    }
}

var sources = Array.Empty<RagSource>();
var retriever = new DelegateRetriever("evaluation-sources", (_, _, _) =>
    Task.FromResult<IEnumerable<RagSource>>(sources));
var paths = new ArtifactPaths(work);
var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton<IEdgePaths>(paths);
services.AddQavrenEdge(edge => edge.UseModelPaths(paths)
    .AddOnnxChat(preset, pipeline: pipeline => pipeline.UseRag(retriever))
    .AddHuggingFaceModelSource());
await using var provider = services.BuildServiceProvider();
var provisioner = provider.GetRequiredService<IChatModelProvisioner>();
Console.WriteLine($"Provisioning {preset.Id}: {provisioner.Plan().Directory}");
await provisioner.ProvisionAsync();
foreach (var file in preset.Manifest.Files)
{
    var path = Path.Combine(provisioner.Plan().Directory, file.RelativePath);
    await using var stream = File.OpenRead(path);
    var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
    if (stream.Length != file.SizeBytes || digest != file.Sha256)
    {
        throw new InvalidDataException($"Pinned model file verification failed: {path}");
    }
}
await provider.GetRequiredService<IEdgeHost>().EnsureStartedAsync();
var chat = provider.GetRequiredService<IChatClient>();
foreach (var scenario in fixture.Scenarios.Take(scenarioLimit))
{
    sources = scenario.Passages.Select((text, index) => new RagSource($"{scenario.Id}-{index + 1}", text)).ToArray();
    foreach (var question in scenario.Questions)
    {
        var key = $"{preset.Id}/{question.Id}";
        var input = JsonSerializer.Serialize(new Input(scenario.Id, scenario.Passages, question), EvaluationJsonContext.Default.Input);
        var inputHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        if (completed.TryGetValue(key, out var existing))
        {
            if (existing.InputSha256 != inputHash)
            {
                throw new InvalidDataException($"Inputs changed after generation for {key}.");
            }
            continue;
        }

        var response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, question.Text)]);
        var status = response.GetTurnStatus() ?? throw new InvalidDataException($"Missing turn status: {key}");
        if (response.AdditionalProperties?.TryGetValue(RagCitations.SourcesPropertyKey, out var included) != true
            || included is not IReadOnlyList<RagSource> shown
            || shown.Count != sources.Length
            || shown.Where((source, i) => source.Text != sources[i].Text || source.Ordinal != i + 1).Any())
        {
            throw new InvalidDataException($"The model was not shown every full source in order: {key}");
        }

        var result = new Result(scenario.Id, question.Id, preset.Id, inputHash, response.Text,
            response.FinishReason?.ToString() ?? throw new InvalidDataException($"Missing finish reason: {key}"),
            status.StopReason.ToString(), status.GeneratedTokens, status.Duration.TotalSeconds, status.TokensPerSecond);
        await File.AppendAllTextAsync(resultPath, JsonSerializer.Serialize(result, EvaluationJsonContext.Default.Result) + "\n");
        completed.Add(key, result);
        Console.WriteLine($"{key}: {status.StopReason}, {status.GeneratedTokens} tokens, {status.Duration.TotalSeconds:F2}s, {status.TokensPerSecond:F2} tokens/s");
    }
}

sealed record Fixture(Scenario[] Scenarios);
sealed record Scenario(string Id, string[] Passages, Question[] Questions);
sealed record Question(string Id, string Text, string Kind);
sealed record Input(string Id, string[] Passages, Question Question);
sealed record Result(string ScenarioId, string QuestionId, string ModelId, string InputSha256, string Answer,
    string FinishReason, string StopReason, int GeneratedTokens, double DurationSeconds, double TokensPerSecond);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Fixture))]
[JsonSerializable(typeof(Result))]
[JsonSerializable(typeof(Input))]
sealed partial class EvaluationJsonContext : JsonSerializerContext;

sealed class ArtifactPaths(string root) : IEdgePaths, IEdgeModelPaths
{
    public string Data => Ensure(Path.Combine(root, "data"));
    public string Cache => Ensure(Path.Combine(root, "cache"));
    public string Models => Ensure(Path.Combine(root, "models"));
    public string OrtCache => Ensure(Path.Combine(root, "ort-cache"));
    private static string Ensure(string path) { Directory.CreateDirectory(path); return path; }
}
