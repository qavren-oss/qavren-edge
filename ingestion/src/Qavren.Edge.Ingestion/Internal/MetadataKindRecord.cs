using Microsoft.Data.Sqlite;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// The kind each selected metadata column was registered under. One source file, compiled into the
/// core and into the DataIngestion satellite, so both writers check the same record. The table's
/// name does not follow <c>StateTablePrefix</c>: a column belongs to the collection's table, not to
/// the registration that added it, and a writer handed only the collection knows no prefix.
/// </summary>
internal static class MetadataKindRecord
{
    /// <summary>
    /// The table, written by <c>IngestionMetadataMigration</c>. No state table can take this name:
    /// theirs end in <c>_document</c>, <c>_run</c>, <c>_meta</c> or <c>_generation</c>.
    /// </summary>
    internal const string Table = "qedge_ingest_metadata_kind";

    /// <summary>
    /// The column holding the kind. Its name marks the table as this library's: a host's own table
    /// under <see cref="Table"/> has no such column, so it is not read and the migration cannot
    /// write into it.
    /// </summary>
    internal const string KindColumn = "qedge_kind";

    /// <summary>
    /// Asserts every declared field was recorded under its declared kind, and that no recorded access
    /// field whose column is still there is left out: nothing would keep its values current.
    /// </summary>
    /// <returns>Whether the collection has a record at all, of a column that is still there or not.</returns>
    /// <exception cref="EdgeConfigurationException">6011, naming the field.</exception>
    internal static async Task<bool> VerifyAsync(
        IEdgeDatabase database,
        string dataTable,
        IReadOnlyList<IngestionMetadataField> fields,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Field, string Kind, bool Stored)> rows = [];
        var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            if (await connection.ScalarAsync<long>(
                $"SELECT COUNT(*) FROM pragma_table_info($n) WHERE name IN ('collection', 'field', '{KindColumn}')",
                [new SqliteParameter("$n", Table)],
                cancellationToken).ConfigureAwait(false) == 3)
            {
                rows = await connection.QueryAsync(
                    $"""
                     SELECT k."field", k."{KindColumn}", c.name IS NOT NULL FROM "{Table}" k
                     LEFT JOIN pragma_table_info($t) c ON c.name = k."field" COLLATE NOCASE
                     WHERE k."collection" = $t
                     """,
                    reader => (reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)),
                    [new SqliteParameter("$t", dataTable)],
                    cancellationToken).ConfigureAwait(false);
            }
        }

        var recorded = rows.Where(r => r.Stored).ToDictionary(r => r.Field, r => r.Kind, StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!recorded.Remove(field.Name, out var kind))
            {
                throw Mismatch(
                    $"Metadata field '{field.Name}' is declared {field.Kind}; collection '{dataTable}' has no record of its kind.",
                    "declare the field in AddIngestion for this collection and raise " +
                    "IngestionOptions.MetadataMigrationVersion, so the migration records it.");
            }

            if (kind != field.Kind.ToString())
            {
                throw Mismatch(
                    $"Metadata field '{field.Name}' is declared {field.Kind}; collection '{dataTable}' records it as {kind}.",
                    $"a recorded kind does not change. For {field.Kind}, declare a field under a new name. Declare this one " +
                    $"{kind} again{(field.Kind == IngestionMetadataKind.Access ? ", and do not filter for access on it" : "")}.");
            }
        }

        foreach (var (name, kind) in recorded)
        {
            if (kind != nameof(IngestionMetadataKind.Display))
            {
                throw Mismatch(
                    $"Collection '{dataTable}' records metadata field '{name}' as {kind}, and it is not declared.",
                    "declare it, or drop its index and column once no search filters on it.");
            }
        }

        return rows.Count != 0;

        static EdgeConfigurationException Mismatch(string message, string remediation) =>
            new(EdgeErrorCode.IngestionCollectionSchemaMismatch, message + " Remediation: " + remediation);
    }
}
