using Microsoft.Data.Sqlite;
using SQLitePCL;
using Xunit;

namespace Qavren.Edge.Sqlite.Tests;

internal static class BackupFixture
{
    internal static async Task ProveAsync(IEdgeDatabase database, string path, SqliteKey? key, CancellationToken ct)
    {
        var writer = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var writerScope = writer.ConfigureAwait(false);
        await writer.ExecuteAsync("""
            PRAGMA wal_autocheckpoint=0;
            PRAGMA user_version=42;
            CREATE TABLE pairs(id INTEGER PRIMARY KEY);
            CREATE TABLE padding(payload BLOB);
            INSERT INTO padding VALUES(zeroblob(600000));
            CREATE VIRTUAL TABLE docs USING fts5(body);
            CREATE VIRTUAL TABLE vectors USING vec0(embedding float[2]);
            INSERT INTO pairs VALUES(1),(2);
            INSERT INTO docs VALUES('saffron');
            INSERT INTO vectors(rowid,embedding) VALUES(7,'[1,0]'),(8,'[0,1]');
            """, cancellationToken: ct).ConfigureAwait(false);
        var wal = database.Path + "-wal";
        var before = new FileInfo(wal).Length;
        Assert.True(before > 0);
        var settings = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        if (key is not null)
        {
            settings.Password = key.ToConnectionStringPassword();
        }

        var reports = new List<SqliteBackupProgress>();
        var notifications = new BackupProgress(value =>
        {
            Assert.False(File.Exists(path));
            reports.Add(value);
            if (reports.Count == 1)
            {
                using var command = writer.CreateCommand();
                command.CommandText = "BEGIN; INSERT INTO pairs VALUES(3),(4); COMMIT;";
                command.ExecuteNonQuery();
                var after = new FileInfo(wal).Length;
                Assert.True(after > before);
                TestContext.Current.TestOutputHelper?.WriteLine($"pages {value.TotalPages}, WAL {before} -> {after}");
            }
        });
        var result = await database.BackupAsync(path, key, notifications, ct).ConfigureAwait(false);
        Assert.True(result.Verified);
        Assert.Equal(new FileInfo(path).Length, result.SizeBytes);
        Assert.False(File.Exists(path + "-wal"));
        Assert.False(File.Exists(path + "-shm"));
        Assert.True(reports.Count > 1);
        Assert.Equal(reports[^1].TotalPages, reports[^1].PagesCopied);
        Assert.Equal(reports.OrderBy(r => r.PagesCopied), reports);
        Assert.All(reports, r => Assert.Equal(reports[0].TotalPages, r.TotalPages));

        await database.CheckpointAsync(ct).ConfigureAwait(false);
        Assert.Equal(0, new FileInfo(wal).Length);
        Assert.Equal(4L, await writer.ScalarAsync<long>("SELECT count(*) FROM pairs", cancellationToken: ct).ConfigureAwait(false));
        await CheckFullAsync(writer, path + ".full", key, ct).ConfigureAwait(false);
        settings.Mode = SqliteOpenMode.ReadOnly;
        using var copy = new SqliteConnection(settings.ToString());
        copy.Open();
        await VerifyAsync(copy, ct).ConfigureAwait(false);
        if (key is not null)
        {
            RejectKey(settings, string.Empty);
            RejectKey(settings, "incorrect");
        }
    }

    private static async Task CheckFullAsync(SqliteConnection reader, string path, SqliteKey? key, CancellationToken ct)
    {
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Password = key?.ToConnectionStringPassword() ?? string.Empty,
        }.ToString());
        writer.Open();
        await writer.ExecuteAsync("PRAGMA max_page_count=1", cancellationToken: ct).ConfigureAwait(false);
        using var backup = raw.sqlite3_backup_init(writer.Handle, "main", reader.Handle, "main");
        Assert.False(backup.IsInvalid);
        var step = raw.sqlite3_backup_step(backup, -1);
        var finish = raw.sqlite3_backup_finish(backup);
        Assert.True(backup.IsInvalid || backup.IsClosed);
        Assert.Equal(raw.SQLITE_FULL, step);
        Assert.Equal(step, finish);
    }

    private static async Task VerifyAsync(SqliteConnection copy, CancellationToken ct)
    {
        Assert.Equal(42, await copy.ScalarAsync<int>("PRAGMA user_version", cancellationToken: ct).ConfigureAwait(false));
        Assert.Equal(2L, await copy.ScalarAsync<long>("SELECT count(*) FROM pairs", cancellationToken: ct).ConfigureAwait(false));
        Assert.Equal(1L, await copy.ScalarAsync<long>("SELECT rowid FROM docs WHERE docs MATCH 'saffron'",
            cancellationToken: ct).ConfigureAwait(false));
        Assert.Equal(7L, await copy.ScalarAsync<long>("SELECT rowid FROM vectors WHERE embedding MATCH '[1,0]' AND k=1",
            cancellationToken: ct).ConfigureAwait(false));
    }

    private static void RejectKey(SqliteConnectionStringBuilder settings, string password)
    {
        settings.Password = password;
        using var copy = new SqliteConnection(settings.ToString());
        var error = Assert.Throws<SqliteException>(() =>
        {
            copy.Open();
            using var command = copy.CreateCommand();
            command.CommandText = "SELECT count(*) FROM sqlite_schema";
            command.ExecuteScalar();
        });
        Assert.Equal(raw.SQLITE_NOTADB, error.SqliteErrorCode);
    }
}

internal sealed class BackupProgress(Action<SqliteBackupProgress> callback) : IProgress<SqliteBackupProgress>
{
    public void Report(SqliteBackupProgress value) => callback(value);
}
