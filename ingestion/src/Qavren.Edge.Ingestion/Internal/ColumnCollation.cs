using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Qavren.Edge.Ingestion.Internal;

/// <summary>
/// The collation SQLite compares a column's text under. No pragma reports it, so it is asked of the
/// library itself, which answers from the parsed schema rather than from the text of the DDL.
/// </summary>
internal static class ColumnCollation
{
    /// <summary>
    /// Whether <paramref name="column"/> compares text byte for byte. A column that is not there, or
    /// that SQLite cannot describe, is not known to and answers false.
    /// </summary>
    /// <param name="connection">An open connection.</param>
    /// <param name="table">The table's name, unquoted.</param>
    /// <param name="column">The column's name, unquoted.</param>
    /// <returns>True when the column's collation is <c>BINARY</c>.</returns>
    internal static bool IsBinary(SqliteConnection connection, string table, string column) =>
        raw.sqlite3_table_column_metadata(
            connection.Handle, null, table, column, out _, out var collation, out _, out _, out _) == raw.SQLITE_OK
        && string.Equals(collation, "BINARY", StringComparison.OrdinalIgnoreCase);
}
