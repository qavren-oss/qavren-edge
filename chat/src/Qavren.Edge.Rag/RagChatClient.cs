using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qavren.Edge.Rag.Internal;

namespace Qavren.Edge.Rag;

/// <summary>Retrieve, assemble, stream, cite. Ordinary MEAI middleware.</summary>
/// <remarks>
/// <para>
/// It is <see cref="DelegatingChatClient"/> middleware and <b>not</b> a facade: it references no
/// ONNX package, no <c>Qavren.Edge.Chat.Onnx</c> and no <c>Qavren.Edge.VectorData</c>, which is what
/// lets <c>UseRag()</c> sit over an Azure OpenAI client, an <see cref="ExtractiveChatClient"/>, or
/// anything else that is an <see cref="IChatClient"/>.
/// </para>
/// <para>
/// It does <b>not</b> type-test its inner client and has no special case for
/// <see cref="ExtractiveChatClient"/>. The structured sources travel inward over
/// <see cref="RagCitations.SourcesPropertyKey"/>, a documented public key, which is what keeps the
/// no-LLM floor reproducible outside this package.
/// </para>
/// </remarks>
public sealed class RagChatClient : DelegatingChatClient
{
    private readonly ILogger _logger;

    /// <summary>Creates the middleware over an inner client and a retriever.</summary>
    /// <param name="innerClient">The client the turn is delegated to.</param>
    /// <param name="retriever">Where the sources come from.</param>
    /// <param name="options">Null takes every <see cref="RagOptions"/> default.</param>
    /// <param name="loggerFactory">Null logs nothing.</param>
    public RagChatClient(
        IChatClient innerClient,
        IEdgeRetriever retriever,
        RagOptions? options = null,
        ILoggerFactory? loggerFactory = null)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(retriever);

        Retriever = retriever;
        Options = options ?? new RagOptions();
        _logger = loggerFactory?.CreateLogger<RagChatClient>() ?? NullLogger<RagChatClient>.Instance;
    }

    /// <summary>The retriever this pipeline asks.</summary>
    public IEdgeRetriever Retriever { get; }

    /// <summary>The options this pipeline was built with.</summary>
    public RagOptions Options { get; }

    internal RagStatistics Statistics { get; } = new();

    /// <summary>
    /// <c>GetStreamingResponseAsync(...).ToChatResponseAsync(ct)</c>, plus citation and metadata fixes.
    /// The citation list is moved from the streaming carrier - an empty <c>TextContent</c> on the
    /// final update - onto the aggregated assistant message's first <c>TextContent</c>, whose
    /// <c>Text</c> is the same concatenation the spans already index, and the emptied carrier is
    /// dropped. The offsets are <b>not</b> recomputed, because the string does not change. The
    /// fix-up exists because MEAI's aggregation may coalesce adjacent <c>TextContent</c>s, so the
    /// content holding the full text is the only one whose identity survives it.
    /// </summary>
    /// <param name="messages">The conversation.</param>
    /// <param name="options">The caller's options. Never mutated.</param>
    /// <param name="cancellationToken">Cancels the turn. Never converted into another exception.</param>
    /// <returns>The aggregated response.</returns>
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await GetStreamingResponseAsync(messages, options, cancellationToken)
            .ToChatResponseAsync(cancellationToken)
            .ConfigureAwait(false);

        // MEAI aggregates updates with MessageId onto the message, including the final metadata.
        if (Options.AttachSourcesToResponse && response.Messages.LastOrDefault()?.AdditionalProperties is { } metadata &&
            metadata.TryGetValue(RagCitations.SourcesPropertyKey, out var sources) &&
            metadata.TryGetValue(RagCitations.GroundedPropertyKey, out var grounded))
        {
            response.AdditionalProperties ??= [];
            response.AdditionalProperties.TryAdd(RagCitations.SourcesPropertyKey, sources);
            response.AdditionalProperties.TryAdd(RagCitations.GroundedPropertyKey, grounded);
        }

        if (Options.AttachEvidenceToResponse &&
            response.Messages.LastOrDefault()?.AdditionalProperties?.TryGetValue(
                RagCitations.EvidencePropertyKey, out var value) == true && value is RagEvidence evidence)
        {
            (response.AdditionalProperties ??= [])[RagCitations.EvidencePropertyKey] = evidence;
        }

        MoveCitationsOntoTheAggregatedText(response);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        RetrievalScope? scope = null;
        if (options?.AdditionalProperties?.TryGetValue(RetrievalScope.PropertyKey, out var selection) == true)
        {
            scope = selection as RetrievalScope ?? throw RetrievalScope.Invalid();
            options = options.Clone().SetRetrievalScope(null);
            options.AdditionalProperties?.Remove(RagCitations.SourcesPropertyKey);
        }

        if (scope is null ? Options.RequireScope : !Retriever.SupportsScope)
        {
            throw RetrievalScope.Invalid();
        }

        var conversation = messages as IReadOnlyList<ChatMessage> ?? [.. messages];

        var skipped = Options.ShouldRetrieve is { } shouldRetrieve && !shouldRetrieve(conversation, options);
        if (skipped && !Options.AttachEvidenceToResponse)
        {
            await foreach (var passthrough in InnerClient
                .GetStreamingResponseAsync(conversation, options, cancellationToken)
                .ConfigureAwait(false))
            {
                ClearInnerMetadata(passthrough);
                yield return passthrough;
            }

            yield break;
        }

        var retrieval = skipped
            ? new Retrieval([], null, RagRetrievalOutcome.Skipped, 0)
            : await RetrieveAsync(conversation, scope, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Step 5. An empty *result* short-circuits; an empty result because the retriever THREW
        // does not - that turn continues ungrounded, which is what ContinueOnRetrievalFailure
        // promises.
        if (!skipped && retrieval.Included.Count == 0 && retrieval.Outcome != RagRetrievalOutcome.Failed &&
            Options.ShortCircuitOnNoContext)
        {
            RagLog.NoContext(_logger, Retriever.Name);
            Statistics.LastGrounded = false;

            var answer = new ChatResponseUpdate(ChatRole.Assistant, RagPrompts.DefaultNoContextAnswer)
            {
                FinishReason = ChatFinishReason.Stop,
            };

            if (Options.AttachSourcesToResponse)
            {
                Publish(answer, [], grounded: false);
            }

            PublishEvidence(answer, retrieval);
            yield return answer;
            yield break;
        }

        var innerMessages = retrieval.Block is { Length: > 0 } block
            ? InjectContext(conversation, block)
            : conversation;

        // Step 6, second carrier. The caller's instance is never written to: MEAI's contract
        // permits an implementation to mutate what it is handed, which is exactly why this one
        // does not.
        var innerOptions = options?.Clone() ?? new ChatOptions();
        if (retrieval.Included.Count > 0)
        {
            innerOptions.AdditionalProperties ??= [];
            // Keep private source and document identifiers on the application side.
            innerOptions.AdditionalProperties[RagCitations.SourcesPropertyKey] =
                retrieval.Included.Any(source => source.Document is not null)
                    ? retrieval.Included.Select(source => source with { Document = null }).ToArray()
                    : retrieval.Included;
        }

        var accumulated = skipped ? null : new StringBuilder();
        ChatResponseUpdate? pending = null;

        await foreach (var update in InnerClient
            .GetStreamingResponseAsync(innerMessages, innerOptions, cancellationToken)
            .ConfigureAwait(false))
        {
            if (pending is not null)
            {
                ClearInnerMetadata(pending);
                yield return pending;
            }

            accumulated?.Append(update.Text);
            pending = update;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (pending is null)
        {
            if (!Options.AttachEvidenceToResponse)
            {
                yield break;
            }

            pending = new ChatResponseUpdate(ChatRole.Assistant, (string?)null);
        }

        ClearInnerMetadata(pending, final: true);
        if (skipped)
        {
            PublishEvidence(pending, retrieval);
        }
        else
        {
            Finalise(pending, accumulated!.ToString(), retrieval);
        }

        yield return pending;
    }

    /// <summary>
    /// Returns <c>this</c>, <see cref="IEdgeRetriever"/> and <see cref="RagOptions"/>, then
    /// delegates inward - so <c>GetService&lt;ChatClientMetadata&gt;()</c> still reaches the leaf
    /// through the stack, which is what keeps Semantic Kernel and Agent Framework working over a
    /// RAG pipeline.
    /// </summary>
    /// <param name="serviceType">The service asked for.</param>
    /// <param name="serviceKey">A key, for a keyed service.</param>
    /// <returns>The service, or null.</returns>
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is null)
        {
            if (serviceType == typeof(RagChatClient))
            {
                return this;
            }

            // Exactly the declared type, not "anything the retriever happens to satisfy": a
            // retriever that also implements the asked-for service (a composite one implementing
            // IChatClient is the obvious case) must not be handed back in place of delegating
            // inward, or GetService<ChatClientMetadata>() stops reaching the leaf - which is the
            // one guarantee this override exists to protect.
            if (serviceType == typeof(IEdgeRetriever))
            {
                return Retriever;
            }

            if (serviceType == typeof(RagOptions))
            {
                return Options;
            }
        }

        return base.GetService(serviceType, serviceKey);
    }

    private async ValueTask<Retrieval> RetrieveAsync(
        IReadOnlyList<ChatMessage> conversation, RetrievalScope? scope, CancellationToken cancellationToken)
    {
        Statistics.Ask();
        var query = BuildQuery(conversation);
        var keywords = (Options.KeywordExtractor ?? RagOptions.ExtractKeywords)(query);

        IReadOnlyList<RagSource> retrieved = [];
        var failed = false;
        var start = Stopwatch.GetTimestamp();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scope is not { IsEmpty: true })
            {
                var request = new RetrievalRequest { Top = Options.Top, Keywords = keywords, Scope = scope };
                retrieved = await Retriever.RetrieveAsync(query, request, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            failed = true;
            var failures = Statistics.RetrievalFailed();
            if (scope is not null)
            {
                // Provider messages can contain private filter values.
                var failure = new EdgeRagException(EdgeErrorCode.RagRetrievalFailed,
                    "Scoped retrieval failed. Check the index, model availability and filter translation.",
                    retrieverName: Retriever.Name);
                RagLog.RetrievalFailed(_logger, Retriever.Name, failures, failure);
                throw failure;
            }

            RagLog.RetrievalFailed(_logger, Retriever.Name, failures, error);

            if (!Options.ContinueOnRetrievalFailure)
            {
                throw new EdgeRagException(
                    EdgeErrorCode.RagRetrievalFailed,
                    "The retriever threw and RagOptions.ContinueOnRetrievalFailure is false.",
                    retrieverName: Retriever.Name,
                    remediation:
                        "Leave RagOptions.ContinueOnRetrievalFailure true to answer ungrounded " +
                        "instead, or fix the retriever - the original failure is the inner exception.",
                    innerException: error);
            }
        }

        var elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Statistics.LastRetrievalMs = elapsedMs;
        Statistics.LastRetrievedCount = retrieved.Count;
        Statistics.LastScoreKind = retrieved.Count > 0 ? retrieved[0].ScoreKind : null;

        RagLog.Retrieved(_logger, Retriever.Name, retrieved.Count, elapsedMs);
        RagLog.RetrievalQuery(_logger, query);

        if (retrieved.Count == 0)
        {
            Statistics.LastContextTokens = 0;
            return new Retrieval([], null, failed ? RagRetrievalOutcome.Failed : RagRetrievalOutcome.Empty, 0);
        }

        var block = RagPrompts.Format(retrieved, Options, out var included, Options.AttachEvidenceToResponse);
        var contextTokens = (Options.TokenCounter ?? RagPrompts.EstimateTokens)(block);

        Statistics.LastContextTokens = contextTokens;
        RagLog.ContextAssembled(_logger, included.Count, retrieved.Count, contextTokens);
        RagLog.ContextBlock(_logger, block);

        return new Retrieval(included, block, RagRetrievalOutcome.Succeeded, retrieved.Count);
    }

    private string BuildQuery(IReadOnlyList<ChatMessage> conversation)
    {
        if (Options.QuerySource == RetrievalQuerySource.AllUserMessages)
        {
            var builder = new StringBuilder();
            foreach (var message in conversation)
            {
                if (message.Role != ChatRole.User || message.Text.Length == 0)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(message.Text);
            }

            return builder.ToString();
        }

        for (var i = conversation.Count - 1; i >= 0; i--)
        {
            if (conversation[i].Role == ChatRole.User)
            {
                return conversation[i].Text;
            }
        }

        return string.Empty;
    }

    // Step 6, first carrier. Immediately before the NEWEST user message, pinned, so the chat
    // package's reducer cannot evict the grounding the whole recipe exists to supply.
    private List<ChatMessage> InjectContext(IReadOnlyList<ChatMessage> conversation, string block)
    {
        var contextMessage = new ChatMessage(Options.ContextRole, block)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [RagCitations.ContextMessagePropertyKey] = true,
            },
        };

        var injected = new List<ChatMessage>(conversation.Count + 1);
        injected.AddRange(conversation);

        var insertAt = injected.Count;
        for (var i = injected.Count - 1; i >= 0; i--)
        {
            if (injected[i].Role == ChatRole.User)
            {
                insertAt = i;
                break;
            }
        }

        injected.Insert(insertAt, contextMessage);
        return injected;
    }

    private void Finalise(ChatResponseUpdate final, string answer, Retrieval retrieval)
    {
        var resolved = 0;
        var unresolved = 0;
        if (Options.EmitCitations && retrieval.Included.Count > 0)
        {
            var citations = RagCitations.Build(answer, retrieval.Included, out resolved, out unresolved,
                includeSourceDetails: !Options.AttachEvidenceToResponse || Options.AttachSourcesToResponse);

            RagCitations.AttachTo(final, citations);
            Statistics.LastCitationsAttached = citations.Count;
            Statistics.LastCitationsUnresolved = unresolved;

            RagLog.CitationsAttached(_logger, citations.Count, retrieval.Included.Count);

            if (unresolved > 0)
            {
                RagLog.CitationUnresolved(_logger, unresolved);
            }
        }

        RagLog.Answer(_logger, answer);
        Statistics.LastGrounded = retrieval.Grounded;

        if (Options.AttachSourcesToResponse)
        {
            Publish(final, retrieval.Included, retrieval.Grounded);
        }

        PublishEvidence(final, retrieval, resolved, unresolved);
    }

    // A nested client cannot describe this stage's retrieval or override its publication policy.
    private void ClearInnerMetadata(ChatResponseUpdate update, bool final = false)
    {
        if (update.AdditionalProperties is not { } properties)
        {
            return;
        }

        // The provider may share one dictionary across updates. Only the final one receives evidence.
        if (properties.ContainsKey(RagCitations.EvidencePropertyKey) ||
            (Options.AttachEvidenceToResponse && (final || properties.ContainsKey(RagCitations.SourcesPropertyKey) ||
                properties.ContainsKey(RagCitations.GroundedPropertyKey))))
        {
            update.AdditionalProperties = properties.Clone();
            update.AdditionalProperties.Remove(RagCitations.EvidencePropertyKey);
            if (Options.AttachEvidenceToResponse)
            {
                update.AdditionalProperties.Remove(RagCitations.SourcesPropertyKey);
                update.AdditionalProperties.Remove(RagCitations.GroundedPropertyKey);
            }
        }
    }

    private void PublishEvidence(ChatResponseUpdate update, Retrieval retrieval, int resolved = 0, int unresolved = 0)
    {
        if (!Options.AttachEvidenceToResponse)
        {
            return;
        }

        var status = (resolved, unresolved) switch
        {
            _ when retrieval.Included.Count == 0 => RagCitationStatus.Unprocessed,
            _ when !Options.EmitCitations => RagCitationStatus.Disabled,
            (0, 0) => RagCitationStatus.NoMarkers,
            (0, _) => RagCitationStatus.Unresolved,
            (_, 0) => RagCitationStatus.Resolved,
            _ => RagCitationStatus.PartiallyResolved,
        };
        (update.AdditionalProperties ??= [])[RagCitations.EvidencePropertyKey] = new RagEvidence(
            retrieval.Outcome, retrieval.RetrievedCount, retrieval.Included.Count,
            !string.IsNullOrEmpty(retrieval.Block), status, resolved, unresolved);
    }

    private static void Publish(ChatResponseUpdate update, IReadOnlyList<RagSource> sources, bool grounded)
    {
        update.AdditionalProperties ??= [];
        update.AdditionalProperties[RagCitations.SourcesPropertyKey] = sources;
        update.AdditionalProperties[RagCitations.GroundedPropertyKey] = grounded;
    }

    // Spec 11 step 8's non-streaming fix-up, and nothing else.
    private static void MoveCitationsOntoTheAggregatedText(ChatResponse response)
    {
        foreach (var message in response.Messages)
        {
            TextContent? carrier = null;
            TextContent? target = null;

            foreach (var content in message.Contents)
            {
                if (content is not TextContent text)
                {
                    continue;
                }

                if (carrier is null && text.Text.Length == 0 && text.Annotations is { Count: > 0 })
                {
                    carrier = text;
                    continue;
                }

                target ??= text;
            }

            if (carrier is null || target is null)
            {
                continue;
            }

            target.Annotations ??= [];
            foreach (var annotation in carrier.Annotations!)
            {
                target.Annotations.Add(annotation);
            }

            message.Contents.Remove(carrier);
        }
    }

    private readonly record struct Retrieval(
        IReadOnlyList<RagSource> Included, string? Block, RagRetrievalOutcome Outcome, int RetrievedCount)
    {
        public bool Grounded => Included.Count > 0;
    }
}
