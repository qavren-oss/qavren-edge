using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Qavren.Edge.Sqlite.Internal;

internal static class BackupFile
{
    private static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    internal static SqliteBackupResult Create(
        string connectionString, string destination, SqliteKey? key, IProgress<SqliteBackupProgress>? progress,
        CancellationToken ct)
    {
        var source = new SqliteConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            Cache = SqliteCacheMode.Private,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 1,
        };
        var final = Path.GetFullPath(destination);
        var directory = Path.GetDirectoryName(final);
        if (directory is null || !Directory.Exists(directory)
            || string.Equals(final, Path.GetFullPath(source.DataSource), StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(final).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || (OperatingSystem.IsWindows() && final[^1] is '.' or ' ')
            || Sidecars.Any(suffix => final.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
        {
            throw new EdgeBackupException("Choose a new database name in an existing directory.");
        }

        RequireUnused(final);
        var temp = Path.Combine(directory, $".qedge-backup-{Guid.NewGuid():N}.partial");
        var target = new SqliteConnectionStringBuilder
        {
            DataSource = temp,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = 1,
            Password = key?.ToConnectionStringPassword() ?? string.Empty,
        };

        var owned = false;
        try
        {
            Snapshot expected;
            int pages;
            using (var reader = new SqliteConnection(source.ToString()))
            {
                ct.ThrowIfCancellationRequested();
                reader.Open();
                using var snapshot = reader.BeginTransaction(deferred: true);
                using var command = reader.CreateCommand();
                command.Transaction = snapshot;
                expected = ReadSnapshot(command);
                if (Scalar(command, "PRAGMA journal_mode") != "wal")
                {
                    throw new NotSupportedException("Backup requires a WAL source.");
                }

                var size = Number(command, "PRAGMA page_size") * Number(command, "PRAGMA page_count");
                if (new DriveInfo(directory).AvailableFreeSpace < size)
                {
                    throw new EdgeBackupException("Insufficient space for the database snapshot.", raw.SQLITE_FULL);
                }

                ct.ThrowIfCancellationRequested();
                RequireUnused(temp);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                using (File.Open(temp, options))
                {
                    owned = true;
                }

                using var writer = new SqliteConnection(target.ToString());
                writer.Open();
                using var setup = writer.CreateCommand();
                if (key is not null && Scalar(setup, "PRAGMA cipher_status") != "1")
                {
                    throw new EdgeBackupException("The destination encryption codec is inactive.");
                }

                Scalar(setup, "PRAGMA busy_timeout=0");
                pages = Copy(reader, writer, progress, ct);
                ct.ThrowIfCancellationRequested();
                // A WAL source can transfer its journal mode. Fold any destination WAL into the main file.
                if (Scalar(setup, "PRAGMA journal_mode=DELETE") != "delete")
                {
                    throw new EdgeBackupException("Could not finalize the standalone database file.");
                }
            }

            ct.ThrowIfCancellationRequested();
            Verify(target, expected, ct);
            RequireNoSidecars(temp);
            var sizeBytes = new FileInfo(temp).Length;
            ct.ThrowIfCancellationRequested();
            progress?.Report(new(pages, pages));
            RequireUnused(final);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, final, overwrite: false);
            owned = false;
            return new SqliteBackupResult(sizeBytes, Verified: true);
        }
        finally
        {
            if (owned)
            {
                foreach (var suffix in Sidecars)
                {
                    DeleteTemporary(temp + suffix);
                }

                DeleteTemporary(temp);
            }
        }
    }

    private static void DeleteTemporary(string path)
    {
        // A locked orphan must retain its private name. Preserve the original failure.
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool Occupied(string path) =>
        Path.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static void RequireUnused(string path)
    {
        if (Occupied(path))
        {
            throw new EdgeBackupException("The backup destination already exists.");
        }

        RequireNoSidecars(path);
    }

    private static void RequireNoSidecars(string path)
    {
        if (Sidecars.Any(suffix => Occupied(path + suffix)))
        {
            throw new EdgeBackupException("A database sidecar occupies the destination.");
        }
    }

    internal static int Copy(SqliteConnection reader, SqliteConnection writer,
        IProgress<SqliteBackupProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var backup = raw.sqlite3_backup_init(writer.Handle, "main", reader.Handle, "main");
        if (backup is null || backup.IsInvalid)
        {
            throw new EdgeBackupException("SQLite could not start the backup.", raw.sqlite3_errcode(writer.Handle));
        }

        int pages;
        int finish;
        try
        {
            var retries = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var result = raw.sqlite3_backup_step(backup, 64);
                if (result is raw.SQLITE_BUSY or raw.SQLITE_LOCKED && retries < 6)
                {
                    ct.WaitHandle.WaitOne(10 << retries++);
                    continue;
                }

                if (result is not (raw.SQLITE_OK or raw.SQLITE_DONE))
                {
                    throw new EdgeBackupException("SQLite could not advance the backup.", result);
                }

                pages = raw.sqlite3_backup_pagecount(backup);
                if (result == raw.SQLITE_DONE)
                {
                    break;
                }

                retries = 0;
                progress?.Report(new(pages - raw.sqlite3_backup_remaining(backup), pages));
            }
        }
        finally
        {
            finish = raw.sqlite3_backup_finish(backup);
        }

        if (finish != raw.SQLITE_OK)
        {
            throw new EdgeBackupException("SQLite could not finish the backup.", finish);
        }

        return pages;
    }

    private static void Verify(SqliteConnectionStringBuilder target, Snapshot expected, CancellationToken ct)
    {
        using var copy = new SqliteConnection(target.ToString());
        copy.Open();
        raw.sqlite3_progress_handler(copy.Handle, 1000, static state =>
            ((CancellationToken)state).IsCancellationRequested ? 1 : 0, ct);
        try
        {
            // Both bundled engines omit CHECK expressions when parsing a read-only file.
            // Keep the private handle read-write and prohibit writes through SQL instead.
            if (raw.sqlite3_db_readonly(copy.Handle, "main") != 0)
            {
                throw new EdgeBackupException("SQLite could not open the backup for full verification.");
            }

            using var command = copy.CreateCommand();
            Scalar(command, "PRAGMA query_only=ON");
            if (target.Password.Length != 0 && Scalar(command, "PRAGMA cipher_status") != "1")
            {
                throw new EdgeBackupException("The backup could not be reopened with encryption active.");
            }

            var actual = ReadSnapshot(command);
            if (actual.Version != expected.Version || !actual.Schema.SequenceEqual(expected.Schema)
                || Scalar(command, "PRAGMA integrity_check") != "ok")
            {
                throw new EdgeBackupException("The backup failed schema, migration version or integrity verification.");
            }
        }
        finally
        {
            raw.sqlite3_progress_handler(copy.Handle, 0, null, null);
        }
    }

    private static Snapshot ReadSnapshot(SqliteCommand command)
    {
        var version = Number(command, "PRAGMA user_version");
        command.CommandText = "SELECT type,name,tbl_name,sql FROM sqlite_schema ORDER BY type,name";
        using var rows = command.ExecuteReader();
        var schema = new List<(string, string, string, string?)>();
        while (rows.Read())
        {
            schema.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3)));
        }

        return new Snapshot(version, schema);
    }

    private static long Number(SqliteCommand command, string sql) =>
        long.Parse(Scalar(command, sql), CultureInfo.InvariantCulture);

    private static string Scalar(SqliteCommand command, string sql)
    {
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private sealed record Snapshot(long Version, List<(string, string, string, string?)> Schema);
}
