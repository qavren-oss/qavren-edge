using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Qavren.Edge.Sqlite.Internal;

internal static class SleepSqliteCommand
{
    internal static long Execute(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handle = connection.Handle ?? throw new InvalidOperationException("The SQLite connection is not open.");
        var result = raw.sqlite3_busy_timeout(handle, 0);
        if (result != raw.SQLITE_OK)
        {
            throw new SqliteException("Could not set the sleep busy timeout.", result);
        }

        using var registration = cancellationToken.UnsafeRegister(static state => raw.sqlite3_interrupt((sqlite3)state!), handle);
        cancellationToken.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 1;
        var value = command.ExecuteScalar();
        cancellationToken.ThrowIfCancellationRequested();
        return value is long number ? number : 0;
    }
}
