using Microsoft.Data.Sqlite;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// Adds the selected metadata columns to a chunk collection and <c>metadata_hash</c> to its
/// document state table. It adds only what is missing, so a database created before the fields
/// were declared and one created with them end at the same schema, and a later version that
/// declares more fields adds just those.
/// </summary>
/// <param name="version"><see cref="IngestionOptions.MetadataMigrationVersion"/>.</param>
/// <param name="dataTable">The collection's data table, which is the collection name.</param>
/// <param name="tablePrefix">Validated against <c>^[A-Za-z_][A-Za-z0-9_]*$</c> by the caller.</param>
/// <param name="fields">The declared fields, validated by the caller.</param>
internal sealed class IngestionMetadataMigration(
    int version, string dataTable, string tablePrefix, IReadOnlyList<IngestionMetadataField> fields) : IEdgeMigration
{
    /// <summary>The state column holding <see cref="IngestionMetadataField.Fingerprint"/>.</summary>
    internal const string HashColumn = "metadata_hash";

    /// <inheritdoc />
    public int Version { get; } = version;

    /// <inheritdoc />
    public string Name { get; } = $"IngestionMetadata({dataTable})";

    /// <inheritdoc />
    public async Task UpAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        foreach (var field in fields)
        {
            await AddAsync(dataTable, field.Name, field.Type == typeof(long) ? "INTEGER" : "TEXT").ConfigureAwait(false);
            if (field.IsIndexed)
            {
                // The name EdgeVectorSchema.BuildCreateSql gives an IsIndexed property's index.
                await connection.ExecuteAsync(
                    $"""CREATE INDEX IF NOT EXISTS "{dataTable}_{field.Name}_index" ON "{dataTable}"("{field.Name}")""",
                    parameters: null,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        await AddAsync(tablePrefix + "_document", HashColumn, "BLOB").ConfigureAwait(false);

        async Task AddAsync(string table, string column, string type)
        {
            var present = await connection.ScalarAsync<long>(
                "SELECT COUNT(*) FROM pragma_table_info($t) WHERE name = $c",
                [new SqliteParameter("$t", table), new SqliteParameter("$c", column)],
                cancellationToken).ConfigureAwait(false);
            if (present == 0)
            {
                await connection.ExecuteAsync(
                    $"""ALTER TABLE "{table}" ADD COLUMN "{column}" {type}""", parameters: null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }
}
