using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntimeGenAI;
using Qavren.Edge.Onnx;

namespace Qavren.Edge.Chat.Internal;

/// <summary>Everything the producer body needs, handed over once so the loop has no hidden inputs.</summary>
internal sealed class ChatDecodeContext
{
    public required IChatGenerator Generator { get; init; }

    public required IChatTokenStream Stream { get; init; }

    public required StopSequenceMatcher StopMatcher { get; init; }

    public required ChannelWriter<ChatResponseUpdate> Writer { get; init; }

    public required IChatTurnHost Host { get; init; }

    public required IEdgeResourceMonitor Monitor { get; init; }

    public required TimeProvider TimeProvider { get; init; }

    public required ILogger Logger { get; init; }

    public required ChatThermalOptions Thermal { get; init; }

    /// <summary>The managed per-turn output cap.</summary>
    public required int MaxOutputTokens { get; init; }

    /// <summary>The <c>max_length</c> the generator was built with, which is the KV memory cap.</summary>
    public required int MaxLength { get; init; }

    public required int ResolvedContextTokens { get; init; }

    public required int PromptTokens { get; init; }

    public required int PromptTokensAppended { get; init; }

    public required int MessagesDropped { get; init; }

    public required string ModelId { get; init; }

    public required string? ConversationId { get; init; }

    public required string ResponseId { get; init; }

    public required string MessageId { get; init; }

    public required IReadOnlyList<string> UnhonouredOptions { get; init; }

    /// <summary>The thermal reading the pre-flight took, so the first sample window starts there.</summary>
    public required EdgeResourceSnapshot InitialSnapshot { get; init; }

    /// <summary>The timestamp the turn began at, so <c>Duration</c> includes prefill.</summary>
    public required long TurnStartedAt { get; init; }

    /// <summary>The caller's token.</summary>
    public required CancellationToken CancellationToken { get; init; }

    /// <summary>Cancelled when the consumer stops reading, so a blocked write never deadlocks.</summary>
    public required CancellationToken ConsumerGone { get; init; }
}

/// <summary>What the producer body reports back to the turn.</summary>
/// <param name="Status">The turn record the final update carried.</param>
/// <param name="DecodedText">Every decoded fragment, raw, for the conversation cache.</param>
/// <param name="Cancelled">Whether the caller's token cancelled the turn.</param>
/// <param name="Failure">What the native layer threw, when it did.</param>
internal sealed record ChatDecodeResult(
    ChatTurnStatus Status,
    string DecodedText,
    bool Cancelled,
    Exception? Failure);

/// <summary>
/// The producer body: runs on one <c>Task.Run</c>, writes a bounded channel, and <b>never
/// yields</b>. A <c>yield return</c> here would put <c>GenerateNextToken()</c> back on the
/// consumer's thread and undo the whole arrangement.
/// </summary>
/// <remarks>
/// Three details are the reason this loop exists rather than upstream's: stop sequences are matched
/// over a rolling decoded-character buffer; thermal is sampled mid-decode at the monitor's own
/// cache boundary; and throttling paces rather than stops. The writer is always completed in a
/// <c>finally</c>, on success, fault and cancel, and the final update - carrying the real counts
/// and the honest stop reason - is written before any exception is reported.
/// </remarks>
internal static class ChatDecodeLoop
{
    /// <summary>Runs the loop to completion. Never throws: every outcome is in the result.</summary>
    /// <param name="context">The turn.</param>
    /// <returns>The result.</returns>
    public static async Task<ChatDecodeResult> RunAsync(ChatDecodeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var generator = context.Generator;
        var writer = context.Writer;
        var ct = context.CancellationToken;
        var thermal = context.Thermal;
        var logger = context.Logger;

        using var writeCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, context.ConsumerGone);
        var writeToken = writeCancellation.Token;

        var stop = EdgeChatStopReason.Completed;
        var generated = 0;
        var decoded = new StringBuilder();
        var reasoning = new ReasoningParser();
        var timeToFirstToken = TimeSpan.Zero;
        var decodeStartedAt = Stopwatch.GetTimestamp();
        var firstTokenAt = 0L;
        var throttled = false;
        var everThrottled = false;
        var snapshot = context.InitialSnapshot;

        // Both windows are intervals, so both run on the provider's monotonic timestamp, never on
        // GetUtcNow(): a wall clock stepped back an hour (NTP, the user) would otherwise stop the
        // sampling - and with it the thermal abort - for that hour, and turn the next paced wait
        // into an hour-long one.
        var lastSample = context.TimeProvider.GetTimestamp();
        var paceOrigin = lastSample;
        var nextPacedToken = TimeSpan.Zero;
        var cancelled = false;
        Exception? failure = null;

        // The pre-flight already refused an abort-level reading; what it did not do is decide the
        // pace, so the reading it took is evaluated for throttling before the first token.
        throttled = ShouldThrottle(snapshot, thermal);
        if (throttled)
        {
            everThrottled = true;
            ChatTurnLog.ThermalThrottled(logger, thermal.ThrottledTokensPerSecond, snapshot.Thermal, snapshot.ThermalHeadroom);
        }

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                if (context.Host.TerminationRequested)
                {
                    stop = Terminated(context, generated);
                    break;
                }

                // AFTER those two checks, never before them. IsDone() is the one call GenAI 0.15.2
                // leaves outside its C-API OGA_TRY/OGA_CATCH boundary, so reaching it with
                // terminate_session already set aborts the process instead of throwing; see
                // TerminationLatchedGenerator, which is what makes this call safe at all.
                if (generator.IsDone())
                {
                    break;
                }

                var now = context.TimeProvider.GetTimestamp();
                if (context.TimeProvider.GetElapsedTime(lastSample, now) >= thermal.SampleInterval)
                {
                    snapshot = context.Monitor.Read();
                    lastSample = now;

                    // Unknown is 0, BELOW Nominal, so `>=` alone would read "nothing usable" as
                    // "fine". The guard is explicit, not implied by the enum's numbering.
                    var known = snapshot.Thermal != EdgeThermalState.Unknown;

                    if (known && snapshot.Thermal >= thermal.AbortAt)
                    {
                        TryTerminate(generator);
                        ChatTurnLog.ThermalAborted(logger, snapshot.Thermal, generated);
                        stop = EdgeChatStopReason.Thermal;
                        break;
                    }

                    throttled = ShouldThrottle(snapshot, thermal);

                    if (throttled && !everThrottled)
                    {
                        everThrottled = true;
                        ChatTurnLog.ThermalThrottled(
                            logger,
                            thermal.ThrottledTokensPerSecond,
                            snapshot.Thermal,
                            snapshot.ThermalHeadroom);
                    }
                }

                if (throttled)
                {
                    nextPacedToken = await PaceAsync(context, paceOrigin, nextPacedToken, ct).ConfigureAwait(false);
                }

                // The blocking native call, off the caller's thread.
                generator.GenerateNextToken();

                // A cancel or a termination that landed INSIDE that call makes the token it
                // returned with untrustworthy - terminate_session aborts mid-step - so neither is
                // counted or decoded; the turn stops at this boundary with the honest reason.
                ct.ThrowIfCancellationRequested();
                if (context.Host.TerminationRequested)
                {
                    stop = Terminated(context, generated);
                    break;
                }

                // GenAI's CPU search can finish on EOS without appending it. The tail is still the previous token.
                if (generator.TokenCount() == (ulong)(context.PromptTokens + generated) && generator.IsDone())
                {
                    break;
                }

                generated++;

                var text = context.Stream.Decode(generator.LastToken());
                decoded.Append(text);

                if (firstTokenAt == 0)
                {
                    firstTokenAt = Stopwatch.GetTimestamp();
                    timeToFirstToken = Stopwatch.GetElapsedTime(context.TurnStartedAt, firstTokenAt);
                }

                var emit = context.StopMatcher.Push(text, out var matched);
                ChatTurnLog.TokenDecoded(logger, text, context.StopMatcher);

                if (emit.Length > 0)
                {
                    await EmitAsync(context, reasoning, emit, writeToken).ConfigureAwait(false);
                }

                if (matched)
                {
                    stop = EdgeChatStopReason.StopSequence;
                    break;
                }

                // The per-turn OUTPUT cap. max_length is the KV MEMORY cap and, on a cached
                // generator, cannot be changed after construction - spec section 10(e).
                if (generated >= context.MaxOutputTokens)
                {
                    var rest = context.StopMatcher.Finish(out var matchedAtEnd);
                    if (rest.Length > 0)
                    {
                        await EmitAsync(context, reasoning, rest, writeToken).ConfigureAwait(false);
                    }

                    stop = matchedAtEnd ? EdgeChatStopReason.StopSequence : EdgeChatStopReason.MaxOutputTokens;
                    break;
                }
            }

            if (stop == EdgeChatStopReason.Completed)
            {
                // The loop can also leave through IsDone() because the LATCH answered it - a
                // terminate that landed between the checks above and the call. TerminationRequested
                // is written before terminate_session is set, so it is already true here and the
                // honest reason is that termination, not "the model stopped".
                if (context.Host.TerminationRequested)
                {
                    stop = Terminated(context, generated);
                }
                else
                {
                    // Same race, driven by the caller's cancel registration instead.
                    ct.ThrowIfCancellationRequested();
                }
            }

            if (stop == EdgeChatStopReason.Completed)
            {
                // The loop ended because the generator said so: end-of-sequence, or max_length.
                var rest = context.StopMatcher.Finish(out var matchedAtEnd);
                if (rest.Length > 0)
                {
                    await EmitAsync(context, reasoning, rest, writeToken).ConfigureAwait(false);
                }

                if (matchedAtEnd)
                {
                    stop = EdgeChatStopReason.StopSequence;
                }
                else if (generator.TokenCount() >= (ulong)context.MaxLength)
                {
                    stop = EdgeChatStopReason.MaxOutputTokens;
                }
            }
        }
        catch (OnnxRuntimeGenAIException) when (ct.IsCancellationRequested)
        {
            // The caller's cancel registration set terminate_session while GenerateNextToken() was
            // inside native code, and GenAI 0.15.2 reports that as a throw ("Exiting due to
            // terminate flag being set to true") rather than as a returned step. That is the cancel
            // the caller asked for, not a native fault: same outcome as below.
            // NOT IsDone(): its C entry point has no OGA_TRY/OGA_CATCH, so a terminated-state throw
            // there never becomes an OnnxRuntimeGenAIException - it aborts the process. The latch
            // in TerminationLatchedGenerator is what keeps this catch honest.
            cancelled = true;
            stop = EdgeChatStopReason.Cancelled;
        }
        catch (OnnxRuntimeGenAIException) when (context.Host.TerminationRequested)
        {
            // TerminateActiveGeneration() from another thread - MemoryPressure(Critical), Sleeping
            // or a caller - landed inside the native call instead of between two tokens. Spec
            // section 15.3: the stream COMPLETES with StopReason = MemoryPressure / Suspended and
            // FinishReason.Stop; it is not a 7104.
            stop = Terminated(context, generated);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Never converted; reported honestly on the final update, then rethrown by the turn.
            cancelled = true;
            stop = EdgeChatStopReason.Cancelled;
            TryTerminate(generator);
        }
        catch (OperationCanceledException) when (context.ConsumerGone.IsCancellationRequested)
        {
            // The consumer stopped reading. Nobody is left to receive the final update, but the
            // generator is still stopped and the counts are still recorded.
            stop = EdgeChatStopReason.Cancelled;
            TryTerminate(generator);
        }
#pragma warning disable CA1031 // Every native failure is 7104, and the partial answer stays streamed.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            stop = EdgeChatStopReason.Error;
            failure = ex;
        }

        var duration = Stopwatch.GetElapsedTime(context.TurnStartedAt);
        var decodeSeconds = firstTokenAt == 0
            ? 0
            : Stopwatch.GetElapsedTime(decodeStartedAt).TotalSeconds;
        var tokensPerSecond = generated > 0 && decodeSeconds > 0 ? generated / decodeSeconds : 0;

        var status = new ChatTurnStatus(
            stop,
            context.ModelId,
            context.ConversationId,
            context.PromptTokens,
            context.PromptTokensAppended,
            generated,
            context.ResolvedContextTokens,
            context.MessagesDropped,
            timeToFirstToken,
            duration,
            tokensPerSecond,
            snapshot.Thermal,
            everThrottled);

        try
        {
            // Not after a cancel: the text before the held part may never have been delivered.
            if (!cancelled && reasoning.Finish() is { } held)
            {
                await writer.WriteAsync(Update(context, held), context.ConsumerGone).ConfigureAwait(false);
            }

            // Step (g): exactly one final, metadata-only update with the same MessageId - written
            // with the consumer's token only, so a cancelled turn still delivers its counts.
            await writer.WriteAsync(FinalUpdate(context, status), context.ConsumerGone).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The consumer is gone; there is nobody to deliver it to.
        }
        catch (ChannelClosedException)
        {
            // Same race, the channel's spelling of it.
        }
        finally
        {
            // Step (h): ALWAYS, on success, fault and cancel.
            writer.TryComplete();
        }

        return new ChatDecodeResult(status, decoded.ToString(), cancelled, failure);
    }

    /// <summary>
    /// <c>thermal != Unknown &amp;&amp; thermal &gt;= ThrottleAt</c>, or the headroom at its
    /// threshold. Written out because <c>Unknown = 0</c> sorts below <c>Nominal</c>, and because
    /// <c>NaN &gt;= x</c> is false - an unreadable headroom never throttles.
    /// </summary>
    private static bool ShouldThrottle(EdgeResourceSnapshot snapshot, ChatThermalOptions thermal)
    {
        var known = snapshot.Thermal != EdgeThermalState.Unknown;
        var byState = known && snapshot.Thermal >= thermal.ThrottleAt;
        var byHeadroom = thermal.ThrottleHeadroom is { } threshold
            && snapshot.ThermalHeadroom is { } headroom
            && headroom >= threshold;

        return byState || byHeadroom;
    }

    /// <summary>
    /// Waits until the next paced token is due. The schedule is kept as offsets from
    /// <paramref name="origin"/>, a monotonic timestamp, so a wall-clock step cannot stretch or
    /// skip a wait.
    /// </summary>
    private static async Task<TimeSpan> PaceAsync(
        ChatDecodeContext context,
        long origin,
        TimeSpan nextAllowed,
        CancellationToken ct)
    {
        var rate = context.Thermal.ThrottledTokensPerSecond;
        if (rate <= 0 || double.IsNaN(rate) || double.IsInfinity(rate))
        {
            return nextAllowed;
        }

        var interval = TimeSpan.FromSeconds(1.0 / rate);
        var now = context.TimeProvider.GetElapsedTime(origin);

        if (nextAllowed > now)
        {
            await Task.Delay(nextAllowed - now, context.TimeProvider, ct).ConfigureAwait(false);
            return nextAllowed + interval;
        }

        return now + interval;
    }

    /// <summary>
    /// The stop reason for a turn the host was told to terminate, logged as
    /// <c>TurnTerminated</c>. Every one of the loop's four termination exits asks this, so the label
    /// is decided in one place: <c>Suspended</c> while the OS is suspending the app, and
    /// <c>MemoryPressure</c> for every other terminate.
    /// </summary>
    /// <remarks>
    /// The label is read here, after the terminate, from the host's suspend flag. That is right only
    /// because the lifecycle observer sets the flag BEFORE it terminates on <c>Sleeping</c>.
    /// </remarks>
    /// <param name="context">The turn.</param>
    /// <param name="generated">The tokens generated so far, for the log line.</param>
    /// <returns>The stop reason.</returns>
    private static EdgeChatStopReason Terminated(ChatDecodeContext context, int generated)
    {
        var stop = context.Host.SuspendRequested
            ? EdgeChatStopReason.Suspended
            : EdgeChatStopReason.MemoryPressure;
        ChatTurnLog.TurnTerminated(context.Logger, stop, generated);
        return stop;
    }

    private static void TryTerminate(IChatGenerator generator)
    {
        try
        {
            ChatTurnPipeline.Terminate(generator);
        }
#pragma warning disable CA1031 // A generator that has already finished cannot be terminated, and that is not a failure.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static async Task EmitAsync(
        ChatDecodeContext context, ReasoningParser reasoning, string text, CancellationToken ct)
    {
        foreach (var content in reasoning.Push(text))
        {
            await context.Writer.WriteAsync(Update(context, content), ct).ConfigureAwait(false);
        }
    }

    private static ChatResponseUpdate Update(ChatDecodeContext context, AIContent content) =>
        new(ChatRole.Assistant, [content])
        {
            MessageId = context.MessageId,
            ResponseId = context.ResponseId,
            ConversationId = context.ConversationId,
            ModelId = context.ModelId,
        };

    private static ChatResponseUpdate FinalUpdate(ChatDecodeContext context, ChatTurnStatus status)
    {
        var usage = new UsageDetails
        {
            InputTokenCount = status.PromptTokens,
            OutputTokenCount = status.GeneratedTokens,
            TotalTokenCount = status.PromptTokens + status.GeneratedTokens,
        };

        var update = new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)])
        {
            MessageId = context.MessageId,
            ResponseId = context.ResponseId,
            ConversationId = context.ConversationId,
            ModelId = context.ModelId,
            FinishReason = status.StopReason == EdgeChatStopReason.MaxOutputTokens
                ? ChatFinishReason.Length
                : ChatFinishReason.Stop,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [EdgeChatProperties.TurnStatus] = status,
            },
        };

        if (context.UnhonouredOptions.Count > 0)
        {
            update.AdditionalProperties[EdgeChatProperties.UnhonouredOptions] = context.UnhonouredOptions;
        }

        return update;
    }
}
