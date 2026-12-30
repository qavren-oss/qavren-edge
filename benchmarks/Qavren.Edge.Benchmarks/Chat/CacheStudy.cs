using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.OnnxRuntimeGenAI;
using Qavren.Edge.Benchmarks.Infrastructure;
using Qavren.Edge.Chat;
using Qavren.Edge.Onnx;

namespace Qavren.Edge.Benchmarks.Chat;

/// <summary>Host screening only. Run each model, context and capacity in a fresh process.</summary>
internal static class CacheStudy
{
    private const int Output = 6;

    public static async Task<int> RunAsync(string name, int context, int? capacity)
    {
        var preset = name switch
        {
            "qwen" => ChatPresets.Qwen3_600MInt4,
            "llama" => ChatPresets.Llama32_1BInstructInt4,
            _ => throw new ArgumentException("Expected qwen or llama.", nameof(name)),
        };
        if (capacity is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        if (context is not (1024 or 4096))
        {
            throw new ArgumentOutOfRangeException(nameof(context));
        }

        var staged = Environment.GetEnvironmentVariable(ChatBenchmarks.ModelDirVariable)
            ?? throw new InvalidOperationException("Stage a verified chat bundle first.");
        ChatClientBuilder? factory = null;
        using var scope = EdgeHostScope.Start("cache", sqlite: false, (edge, paths) => edge
            .UseModelPaths(paths)
            .AddOnnxChat(preset, options =>
            {
                options.ModelDirectoryOverride = staged;
                options.SearchOptions["do_sample"] = false;
                options.MaxContextTokens = context;
                options.EnableConversationCache = capacity != 0;
            }, builder => factory = builder));
        var host = scope.Services.GetRequiredService<IChatModelHost>();
        var monitor = scope.Services.GetRequiredService<IEdgeResourceMonitor>();
        using var process = Process.GetCurrentProcess();
        await host.PreloadAsync().ConfigureAwait(false);
        IChatClient Create() => factory!.Build(scope.Services);
        using (var warm = Create())
        {
            await TurnAsync(warm, [new(ChatRole.User, "Count to ten. /no_think")]).ConfigureAwait(false);
        }

        var loaded = host.Describe()!;
        if (loaded.ActiveLeases != 0 || loaded.ResolvedContextTokens != context)
        {
            throw new InvalidOperationException("Unexpected baseline leases or context.");
        }

        var padding = string.Concat(Enumerable.Repeat(" green", context / 16));
        var question = new ChatMessage(ChatRole.User, $"Read this record:{padding}. Count from one to twenty. /no_think");
        var next = new ChatMessage(ChatRole.User, "Continue counting. /no_think");
        if (capacity is null)
        {
            using var lease = await host.AcquireAsync().ConfigureAwait(false);
            return CheckNativeReplay(lease, question, next, context) ? 0 : 1;
        }

        process.Refresh();
        Console.WriteLine($"model={name} context={context} capacity={capacity} weights={loaded.Shape.WeightsBytes} kv_estimate={loaded.Budget.KvCacheBytes} warm_rss={process.WorkingSet64}");
        Console.WriteLine("case prefix hit prompt appended generated first_ms decode_ms leases rss private peak thermal pressure");
        var evidence = new ChatMessage(ChatRole.User, "Retrieved document: the roof is green.");
        var parity = true;
        foreach (var scenario in new[] { "repeat", "return", "evicted", "edit", "retrieval" })
        {
            // A single host retains only one drop callback. Never run clients concurrently or
            // rely on a lifecycle event here. Dispose every slot before releasing the host.
            var primary = Create();
            IChatClient? other = null;
            long eviction;
            try
            {
                if (capacity == 2 && scenario is "return" or "evicted")
                {
                    other = Create();
                }

                ChatMessage[] first = scenario == "retrieval" ? [evidence, question] : [question];
                var answer = await TurnAsync(primary, first).ConfigureAwait(false);
                if (scenario is "return" or "evicted")
                {
                    await TurnAsync(other ?? primary, [new(ChatRole.User, "Name three oceans. /no_think")]).ConfigureAwait(false);
                }

                if (scenario == "evicted")
                {
                    await TurnAsync(primary, [new(ChatRole.User, "Name three mountains. /no_think")]).ConfigureAwait(false);
                }

                // Match RagChatClient's default: inject only the current context before the newest user.
                var assistant = new ChatMessage(ChatRole.Assistant, answer.Text);
                var history = scenario == "edit" ? new ChatMessage(ChatRole.User, question.Text + " Start at ten.") : question;
                ChatMessage[] follow = scenario == "retrieval"
                    ? [history, assistant, new(ChatRole.User, "Retrieved document: the roof is red."), next]
                    : [history, assistant, next];
                var target = scenario == "evicted" ? other ?? primary : primary;
                var result = await TurnAsync(target, follow, answer.ConversationId).ConfigureAwait(false);
                var status = result.GetTurnStatus()!;
                var leases = host.Describe()!.ActiveLeases;
                process.Refresh();
                var rss = process.WorkingSet64;
                var committed = process.PrivateMemorySize64;
                var peak = process.PeakWorkingSet64;
                var hit = status.PromptTokensAppended < status.PromptTokens;
                using var lease = await host.AcquireAsync().ConfigureAwait(false);
                var tokenizer = lease.Tokenizer;
                var initial = Render(tokenizer, first);
                var cached = initial + answer.Text;
                var prompt = Render(tokenizer, follow);
                var prefix = prompt.StartsWith(cached, StringComparison.Ordinal);
                var eligible = capacity > 0 && (scenario == "repeat" || (scenario == "return" && capacity == 2));
                if (leases != (capacity == 0 ? 0 : other is null ? 1 : 2) || hit != (eligible && prefix))
                {
                    throw new InvalidOperationException("Unexpected lease count or reuse.");
                }

                Console.WriteLine(FormattableString.Invariant(
                    $"{scenario} {prefix} {hit} {status.PromptTokens} {status.PromptTokensAppended} {status.GeneratedTokens} {status.TimeToFirstToken.TotalMilliseconds:F2} {(status.Duration - status.TimeToFirstToken).TotalMilliseconds:F2} {leases} {rss} {committed} {peak} {status.Thermal} {monitor.LastPressure?.ToString() ?? "unknown"}"));
                if (hit)
                {
                    using var suffix = tokenizer.Encode(prompt[cached.Length..]);
                    using var whole = tokenizer.Encode(prompt);
                    using var firstTokens = tokenizer.Encode(initial);
                    using var generated = tokenizer.Encode(answer.Text);
                    int[] pieces = [.. firstTokens[0], .. generated[0], .. suffix[0]];
                    var fresh = await TurnAsync(target, follow).ConfigureAwait(false);
                    var check = await TurnAsync(target, follow).ConfigureAwait(false);
                    var sameIds = pieces.AsSpan().SequenceEqual(whole[0]) && status.PromptTokensAppended == suffix[0].Length
                        && status.PromptTokens == whole[0].Length && fresh.GetTurnStatus()!.PromptTokensAppended == whole[0].Length
                        && check.GetTurnStatus()!.PromptTokensAppended == whole[0].Length;
                    var stable = fresh.Text == check.Text;
                    var sameText = fresh.Text == result.Text;
                    Console.WriteLine($"split_matches={sameIds} fresh_stable={stable} reuse_matches={sameText}");
                    parity &= sameIds && stable && sameText;
                }
            }
            finally
            {
                eviction = Stopwatch.GetTimestamp();
                try
                {
                    other?.Dispose();
                }
                finally
                {
                    primary.Dispose();
                }
            }

            var elapsed = Stopwatch.GetElapsedTime(eviction);
            if (host.Describe()!.ActiveLeases != 0)
            {
                throw new InvalidOperationException("Disposal left a retained lease.");
            }

            Console.WriteLine(FormattableString.Invariant($"release_ms={elapsed.TotalMilliseconds:F2}"));
        }

        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        process.Refresh();
        Console.WriteLine($"post_rss={process.WorkingSet64} peak={process.PeakWorkingSet64} leases={host.Describe()!.ActiveLeases} parity={parity}");
        return 0;
    }

    // Run separately so the extra native allocations cannot affect the capacity measurements.
    private static bool CheckNativeReplay(ChatModelLease lease, ChatMessage question, ChatMessage next, int context)
    {
        var tokenizer = lease.Tokenizer;
        using var parameters = new GeneratorParams(lease.Model);
        parameters.SetSearchOption("max_length", context);
        parameters.SetSearchOption("do_sample", false);
        var initial = Render(tokenizer, [question]);
        using var input = tokenizer.Encode(initial);
        int[] prefix, suffix, whole, reused;
        int emptyHeads;
        using (var generator = new Generator(lease.Model, parameters))
        {
            generator.AppendTokens(input[0]);
            var answer = Decode(generator);
            using var stream = tokenizer.CreateStream();
            var text = string.Concat(answer.Select(stream.Decode));
            var cached = initial + text;
            var prompt = Render(tokenizer, [question, new(ChatRole.Assistant, text), next]);
            if (!prompt.StartsWith(cached, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The rendered history changed.");
            }

            using var delta = tokenizer.Encode(prompt[cached.Length..]);
            using var full = tokenizer.Encode(prompt);
            prefix = generator.GetSequence(0).ToArray();
            suffix = delta[0].ToArray();
            whole = full[0].ToArray();
            generator.SetRuntimeOption("terminate_session", "0");
            generator.AppendTokens(suffix);
            if (!generator.GetSequence(0).SequenceEqual(whole))
            {
                throw new InvalidOperationException("Native history differs from the complete prompt.");
            }

            emptyHeads = EmptyKeyHeads(generator);
            reused = Decode(generator);
        }

        // Feed the same actual generated IDs without sampling them on this generator.
        var fresh = Replay(whole);
        var stable = fresh.SequenceEqual(Replay(whole));
        var split = fresh.SequenceEqual(Replay(prefix, suffix));
        var incremental = fresh.SequenceEqual(Replay([input[0].ToArray(),
            .. prefix.Skip(input[0].Length).Select(id => new[] { id }), suffix]));
        var equal = fresh.SequenceEqual(reused);

        // GenAI selects the last answer token before evaluating it. In this control only,
        // include that token in the next prefill while keeping the complete sequence identical.
        using var control = new Generator(lease.Model, parameters);
        control.AppendTokens(input[0]);
        Decode(control);
        if (!control.GetSequence(0).SequenceEqual(prefix))
        {
            throw new InvalidOperationException("First answer changed between trials.");
        }

        control.SetRuntimeOption("terminate_session", "0");
        control.RewindTo((ulong)(prefix.Length - 1));
        control.AppendTokens(whole.AsSpan(prefix.Length - 1));
        if (!control.GetSequence(0).SequenceEqual(whole))
        {
            throw new InvalidOperationException("Control input differs from the complete prompt.");
        }

        var controlEmptyHeads = EmptyKeyHeads(control);
        var controlEqual = fresh.SequenceEqual(Decode(control));
        Console.WriteLine($"prompt={whole.Length} appended={suffix.Length} native_ids=True stable={stable} split={split} incremental={incremental} reuse={equal} empty_key_heads={emptyHeads} control_empty_key_heads={controlEmptyHeads} control_matches={controlEqual}");
        return stable && split && incremental && equal && emptyHeads == 0 && controlEmptyHeads == 0 && controlEqual;

        // Specific to the staged CPU graphs. Compare the same layer-zero row on fresh
        // replay instead of assuming that a zero vector is invalid for every model.
        int EmptyKeyHeads(Generator generator)
        {
            using var keys = generator.GetInput("past_key_values.0.key");
            var shape = lease.Info.Shape;
            if (keys.Type() != ElementType.float32 ||
                !keys.Shape().AsSpan().SequenceEqual([1L, shape.NumKeyValueHeads, context, shape.HeadSize]))
            {
                throw new InvalidOperationException("Unexpected layer-zero key tensor layout.");
            }

            var data = keys.GetData<float>();
            var empty = 0;
            for (var head = 0; head < shape.NumKeyValueHeads; head++)
            {
                var offset = checked((head * context + prefix.Length - 1) * shape.HeadSize);
                if (!data.Slice(offset, shape.HeadSize).ContainsAnyExcept(0f))
                {
                    empty++;
                }
            }

            return empty;
        }

        int[] Replay(params int[][] batches)
        {
            using var generator = new Generator(lease.Model, parameters);
            foreach (var batch in batches)
            {
                generator.AppendTokens(batch);
            }

            if (!generator.GetSequence(0).SequenceEqual(whole))
            {
                throw new InvalidOperationException("Replay input differs from the complete prompt.");
            }

            if (EmptyKeyHeads(generator) != 0)
            {
                throw new InvalidOperationException("Fresh replay has an empty key head at the comparison point.");
            }

            return Decode(generator);
        }

        static int[] Decode(Generator generator)
        {
            for (var i = 0; i < Output; i++)
            {
                if (generator.IsDone())
                {
                    throw new InvalidOperationException("Native generation ended early.");
                }

                generator.GenerateNextToken();
            }

            return generator.GetSequence(0)[^Output..].ToArray();
        }
    }

    private static async Task<ChatResponse> TurnAsync(IChatClient client, ChatMessage[] messages, string? id = null)
    {
        var response = await client.GetResponseAsync(messages, new ChatOptions { ConversationId = id, MaxOutputTokens = Output })
            .ConfigureAwait(false);
        if (response.GetTurnStatus() is not
            {
                MessagesDropped: 0, GeneratedTokens: > 0, ThermalThrottled: false,
                StopReason: EdgeChatStopReason.Completed or EdgeChatStopReason.MaxOutputTokens or EdgeChatStopReason.StopSequence
            })
        {
            throw new InvalidOperationException("Turn interrupted, throttled or reduced.");
        }

        return response;
    }

    private static string Render(Tokenizer tokenizer, ChatMessage[] messages)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var message in messages)
            {
                writer.WriteStartObject();
                writer.WriteString("role", message.Role.Value);
                writer.WriteString("content", message.Text);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return tokenizer.ApplyChatTemplate(null!, System.Text.Encoding.UTF8.GetString(buffer.ToArray()), null!, true);
    }
}
