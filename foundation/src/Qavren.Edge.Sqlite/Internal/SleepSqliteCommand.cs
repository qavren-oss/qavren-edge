using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Qavren.Edge.Sqlite.Internal;

internal static class SleepSqliteCommand
{
    internal static long Execute(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handle = connection.Handle ?? throw new InvalidOperationException("The SQLite connection is not open.");
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";
        var busyTimeout = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        var result = raw.sqlite3_busy_timeout(handle, 0);
        if (result != raw.SQLITE_OK)
        {
            throw new SqliteException("Could not set the sleep busy timeout.", result);
        }

        try
        {
            using var registration = cancellationToken.UnsafeRegister(static state => raw.sqlite3_interrupt((sqlite3)state!), handle);
            cancellationToken.ThrowIfCancellationRequested();
            command.CommandText = sql;
            command.CommandTimeout = 1;
            var value = command.ExecuteScalar();
            cancellationToken.ThrowIfCancellationRequested();
            return value is long number ? number : 0;
        }
        finally
        {
            // The handle goes back to the connection pool.
            _ = raw.sqlite3_busy_timeout(handle, busyTimeout);
        }
    }
}
