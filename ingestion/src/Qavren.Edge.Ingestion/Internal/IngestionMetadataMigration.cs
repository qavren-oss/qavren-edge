using Microsoft.Data.Sqlite;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// Adds the selected metadata columns to a chunk collection and <c>metadata_hash</c> to its
/// document state table, and records each field's kind. It adds only what is missing, so a database
/// created before the fields were declared and one created with them end at the same schema, and a
/// later version that declares more fields adds just those.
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

        // NOCASE, as SQLite resolves the collection's own name.
        await connection.ExecuteAsync(
            $"""
             CREATE TABLE IF NOT EXISTS "{MetadataKindRecord.Table}" (
               "collection" TEXT NOT NULL COLLATE NOCASE,
               "field"      TEXT NOT NULL,
               "kind"       TEXT NOT NULL,
               PRIMARY KEY ("collection", "field")
             ) WITHOUT ROWID
             """,
            parameters: null,
            cancellationToken).ConfigureAwait(false);
        foreach (var field in fields)
        {
            // OR IGNORE: rows were written under the recorded kind, so VerifyAsync refuses another one.
            await connection.ExecuteAsync(
                $"""INSERT OR IGNORE INTO "{MetadataKindRecord.Table}"("collection","field","kind") VALUES($c,$f,$k)""",
                [
                    new SqliteParameter("$c", dataTable),
                    new SqliteParameter("$f", field.Name),
                    new SqliteParameter("$k", field.Kind.ToString()),
                ],
                cancellationToken).ConfigureAwait(false);
        }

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

    /// <summary>
    /// Asserts every declared column is stored under its declared type, every text access column is
    /// compared exactly, every declared index is this table's and the kinds are the recorded ones.
    /// <see cref="UpAsync"/> adds only what is missing, so it can neither change a column's type or
    /// kind nor tell that the index name it found belongs to another collection, and it does not run
    /// at all when a declaration changes without a new version.
    /// </summary>
    /// <exception cref="EdgeConfigurationException">6011, naming the field.</exception>
    internal static async Task VerifyAsync(
        IEdgeDatabase database,
        string dataTable,
        IReadOnlyList<IngestionMetadataField> fields,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Name, string Type)> columns;
        IReadOnlyList<(string Name, string Table)> indexes;
        HashSet<string> inexact;
        var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            columns = await connection.QueryAsync(
                "SELECT name, type FROM pragma_table_info($t)",
                reader => (reader.GetString(0), reader.GetString(1)),
                [new SqliteParameter("$t", dataTable)],
                cancellationToken).ConfigureAwait(false);
            indexes = await connection.QueryAsync(
                "SELECT name, tbl_name FROM sqlite_master WHERE type = 'index'",
                reader => (reader.GetString(0), reader.GetString(1)),
                parameters: null,
                cancellationToken).ConfigureAwait(false);
            inexact = [.. fields
                .Where(f => f.Kind == IngestionMetadataKind.Access && f.Type == typeof(string)
                    && !ColumnCollation.IsBinary(connection, dataTable, f.Name))
                .Select(f => f.Name)];
        }

        foreach (var field in fields)
        {
            var stored = columns.FirstOrDefault(c => c.Name == field.Name).Type;
            if (stored is null)
            {
                throw Mismatch(
                    $"Metadata field '{field.Name}' has no column in collection '{dataTable}'.",
                    "raise IngestionOptions.MetadataMigrationVersion so the migration adds it.");
            }

            // SQLite's affinity rules, in their order: INT makes an integer column, then CHAR, CLOB
            // or TEXT a text one. Every other column but a BLOB one stores the text '001' as the
            // number 1.
            var affinity = Has("INT") ? typeof(long) : Has("CHAR") || Has("CLOB") || Has("TEXT") ? typeof(string) : null;
            if (affinity != field.Type)
            {
                throw Mismatch(
                    $"Metadata field '{field.Name}' is declared {field.Type.Name}; collection '{dataTable}' stores it as {stored}.",
                    "a column's type cannot change in place. Declare the field under a new name and drop this column.");
            }

            if (inexact.Contains(field.Name))
            {
                throw Mismatch(
                    $"Access field '{field.Name}' is stored in collection '{dataTable}' under a collation other than BINARY, " +
                    "so a filter for one value also matches others.",
                    "a column's collation cannot change in place. Declare the field under a new name and drop this column.");
            }

            bool Has(string token) => stored.Contains(token, StringComparison.OrdinalIgnoreCase);

            var index = $"{dataTable}_{field.Name}_index";
            if (field.IsIndexed && indexes.FirstOrDefault(i => i.Name == index).Table != dataTable)
            {
                throw Mismatch(
                    $"Metadata field '{field.Name}' is declared indexed; collection '{dataTable}' has no index '{index}' of its own.",
                    "if another collection's table owns that index name, rename the field or the collection. " +
                    "Otherwise raise IngestionOptions.MetadataMigrationVersion so the migration creates it.");
            }
        }

        await MetadataKindRecord.VerifyAsync(database, dataTable, fields, cancellationToken).ConfigureAwait(false);

        static EdgeConfigurationException Mismatch(string message, string remediation) =>
            new(EdgeErrorCode.IngestionCollectionSchemaMismatch, message + " Remediation: " + remediation);
    }
}
