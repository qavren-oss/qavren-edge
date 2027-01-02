using Qavren.Edge.Hosting;

namespace Qavren.Edge.Rag;

/// <summary>Fluent builder for <see cref="CompositeRetriever"/> registrations.</summary>
public sealed class CompositeRetrieverBuilder
{
    private readonly List<Func<IServiceProvider, CompositeRetrieverLane>> _lanes = [];

    /// <summary>Name assigned to the composed <see cref="CompositeRetriever"/>. Defaults to <c>"composite"</c>.</summary>
    public string Name { get; set; } = "composite";

    /// <summary>Appends a pre-built <see cref="CompositeRetrieverLane"/>.</summary>
    /// <param name="lane">The lane to add.</param>
    /// <returns>This builder, for chaining.</returns>
    public CompositeRetrieverBuilder AddLane(CompositeRetrieverLane lane)
    {
        ArgumentNullException.ThrowIfNull(lane);
        _lanes.Add(_ => lane);
        return this;
    }

    /// <summary>Appends a lane resolved lazily from the service provider.</summary>
    /// <param name="retrieverFactory">Builds the lane's <see cref="IEdgeRetriever"/>.</param>
    /// <param name="maxResults">Optional per-turn cap on hits from this lane.</param>
    /// <param name="idPrefix">Optional prefix prepended to each source ID from this lane.</param>
    /// <param name="scoreWeight">Positive score weight relative to sibling lanes.</param>
    /// <param name="required">Whether failures from this lane abort retrieval.</param>
    /// <returns>This builder, for chaining.</returns>
    public CompositeRetrieverBuilder AddLane(
        Func<IServiceProvider, IEdgeRetriever> retrieverFactory,
        int? maxResults = null,
        string? idPrefix = null,
        double scoreWeight = 1.0,
        bool required = true)
    {
        ArgumentNullException.ThrowIfNull(retrieverFactory);
        _lanes.Add(sp => new CompositeRetrieverLane(
            retrieverFactory(sp),
            maxResults,
            idPrefix,
            scoreWeight,
            required));
        return this;
    }

    internal CompositeRetriever Build(IServiceProvider services)
    {
        if (_lanes.Count == 0)
        {
            throw new EdgeRagException(
                EdgeErrorCode.RagRetrieverMissing,
                "AddCompositeRetriever requires at least one configured lane.",
                remediation: "Call AddLane(...) at least once inside AddCompositeRetriever.");
        }

        var resolved = new CompositeRetrieverLane[_lanes.Count];
        for (var i = 0; i < _lanes.Count; i++)
        {
            resolved[i] = _lanes[i](services);
        }

        return new CompositeRetriever(Name, resolved);
    }
}

/// <summary>Builder extensions for <see cref="CompositeRetriever"/>.</summary>
public static class CompositeRetrieverBuilderExtensions
{
    /// <summary>
    /// Registers a <see cref="CompositeRetriever"/> as the singleton <see cref="IEdgeRetriever"/>,
    /// combining multiple retrieval lanes (such as a user database and a bundled reference glossary).
    /// </summary>
    /// <param name="builder">The Qavren.Edge builder.</param>
    /// <param name="configure">Configures the composite lanes.</param>
    /// <param name="options">Optional <see cref="RagOptions"/> configuration.</param>
    /// <returns>The builder, for chaining.</returns>
    public static EdgeBuilder AddCompositeRetriever(
        this EdgeBuilder builder,
        Action<CompositeRetrieverBuilder> configure,
        Action<RagOptions>? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        builder.AddEdgeRag(options);

        var compositeBuilder = new CompositeRetrieverBuilder();
        configure(compositeBuilder);

        return builder.AddRetriever(compositeBuilder.Build);
    }
}
