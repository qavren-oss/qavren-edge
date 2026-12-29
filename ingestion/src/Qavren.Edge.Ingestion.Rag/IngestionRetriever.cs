using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Hosting;
using Qavren.Edge.Ingestion.Internal;
using Qavren.Edge.Rag;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace Qavren.Edge.Ingestion.Rag;

/// <summary>Host policy and public display metadata for ingested chunks.</summary>
public sealed class IngestionRetrieverOptions
{
    /// <summary>Mandatory host predicate, intersected with every request scope.</summary>
    public Expression<Func<Row, bool>>? Filter { get; set; }

    /// <summary>Optional public title for a chunk.</summary>
    public Func<IngestedChunk, string?>? Title { get; set; }

    /// <summary>Optional public HTTPS link. Local paths and credentials are excluded.</summary>
    public Func<IngestedChunk, Uri?>? Uri { get; set; }
}

/// <summary>Registers retrieval over an existing ingestion collection.</summary>
public static class IngestionRagBuilderExtensions
{
    /// <summary>Use the collection registered by AddIngestion for vector and keyword retrieval.</summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="collectionName">Logical ingestion collection name.</param>
    /// <param name="configure">Optional host filter and citation display policy.</param>
    /// <returns>The builder for chaining.</returns>
    public static EdgeBuilder AddIngestionRetriever(this EdgeBuilder builder, string collectionName,
        Action<IngestionRetrieverOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);
        var options = new IngestionRetrieverOptions();
        configure?.Invoke(options);
        return builder.AddRetriever(sp => new IngestionRetriever(sp, collectionName, options));
    }
}

internal sealed class IngestionRetriever(IServiceProvider services, string name, IngestionRetrieverOptions options)
    : IEdgeRetriever
{
    public string Name => name;
    public bool SupportsScope => true;

    public async ValueTask<IReadOnlyList<RagSource>> RetrieveAsync(
        string query, RetrievalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Scope is { IsEmpty: true })
        {
            return [];
        }

        using var snapshot = await services.GetRequiredService<IngestionIndex>()
            .OpenAsync(name, cancellationToken).ConfigureAwait(false);
        var registration = services.GetRequiredService<IngestionRegistry>().Resolve(name);
        var collection = snapshot.Collection;
        var retriever = new VectorStoreRetriever<object, Row>(collection, Project, o =>
        {
            o.Filter = options.Filter;
            o.ScopeFilter = Filter;
            o.PreferHybridSearch = registration.Options.FullTextIndexed;
            o.KeywordProperty = row => row[IngestionColumns.Text];
        });
        return await retriever.RetrieveAsync(query, request, cancellationToken).ConfigureAwait(false);
    }

    private RagSource Project(Row row)
    {
        var chunk = IngestedChunk.FromRecord(row);
        var uri = options.Uri?.Invoke(chunk);
        return new RagSource(chunk.Key, chunk.Text)
        {
            Document = new(chunk.SourceId, chunk.DocumentId),
            Breadcrumb = chunk.Breadcrumb,
            CharStart = chunk.CharStart >= 0 ? chunk.CharStart : null,
            CharEnd = chunk.CharEnd >= 0 ? chunk.CharEnd : null,
            Page = chunk.Page < 0 ? null : chunk.Page,
            Title = options.Title?.Invoke(chunk),
            Uri = uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } ? uri : null,
        };
    }

    private static Expression<Func<Row, bool>> Filter(RetrievalScope scope)
    {
        if (scope.Documents is null)
        {
            var sources = scope.SourceIds!;
            return row => sources.Contains((string)row[IngestionColumns.SourceId]!);
        }

        var parameter = Expression.Parameter(typeof(Row), "row");
        Expression? body = null;
        foreach (var pair in scope.Documents)
        {
            Expression<Func<Row, bool>> match = row =>
                (string)row[IngestionColumns.SourceId]! == pair.SourceId &&
                (string)row[IngestionColumns.DocumentId]! == pair.DocumentId;
            var clause = new Bind(parameter).Visit(match.Body);
            body = body is null ? clause : Expression.OrElse(body, clause);
        }

        return Expression.Lambda<Func<Row, bool>>(body ?? Expression.Constant(false), parameter);
    }

    private sealed class Bind(ParameterExpression row) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => row;
    }
}
