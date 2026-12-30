using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qavren.Edge.Sqlite.Internal;
using Qavren.Edge.Sqlite.Native;
using SQLitePCL;
using Xunit;

namespace Qavren.Edge.Sqlite.Tests;

public sealed class BackupTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task SeedAsync(IEdgeDatabase database, CancellationToken ct)
    {
        var connection = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var scope = connection.ConfigureAwait(false);
        await connection.ExecuteAsync("CREATE TABLE payload(x); INSERT INTO payload VALUES(zeroblob(900000));",
            cancellationToken: ct).ConfigureAwait(false);
    }

#if !ANDROID && !IOS && !MACCATALYST && !WINDOWS
    [Fact]
    public async Task Process_exit_mid_copy_leaves_only_private_temporary_files()
    {
        const string Child = "QEDGE_INTERRUPTED_BACKUP_FIXTURE";
        if (Environment.GetEnvironmentVariable(Child) is { } directory)
        {
            var host = await EdgeTestHost.StartAsync(edge => edge.UseSqliteNative().AddSqlite(o =>
            {
                o.Directory = directory;
                o.DatabaseName = "source.db";
            }), Token);
            await using var scope = host.ConfigureAwait(false);
            await SeedAsync(host.Database, Token);
            await host.Database.BackupAsync(Path.Combine(directory, "published.db"),
                progress: new BackupProgress(_ => Environment.Exit(83)), cancellationToken: Token);
            Assert.Fail("The child must exit without unwinding the backup.");
        }

        var parent = await EdgeTestHost.StartAsync(cancellationToken: Token);
        await using var parentScope = parent.ConfigureAwait(false);
        var info = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            info.ArgumentList.Add(typeof(BackupTests).Assembly.Location);
        }

        info.ArgumentList.Add("-method");
        info.ArgumentList.Add(typeof(BackupTests).FullName + "." + nameof(Process_exit_mid_copy_leaves_only_private_temporary_files));
        info.Environment[Child] = parent.Root;
        using var child = System.Diagnostics.Process.Start(info)!;
        var output = child.StandardOutput.ReadToEndAsync(Token);
        await child.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.True(child.ExitCode == 83, await output.ConfigureAwait(true));
        Assert.False(File.Exists(Path.Combine(parent.Root, "published.db")));
        var orphans = Directory.GetFiles(parent.Root, ".qedge-backup-*.partial");
        Assert.Single(orphans);
        await parent.Database.BackupAsync(Path.Combine(parent.Root, "published.db"), cancellationToken: Token);
        Assert.True(File.Exists(orphans[0]));
    }
#endif

    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("verified")]
    public async Task Cancelling_before_publication_never_leaves_a_copy(string phase)
    {
        var host = await EdgeTestHost.StartAsync(cancellationToken: Token);
        await using var scope = host.ConfigureAwait(false);
        await SeedAsync(host.Database, Token);
        var path = Path.Combine(host.Root, "copy.db");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (phase == "before")
        {
            stop.Cancel();
        }

        var progress = new BackupProgress(value =>
        {
            if ((phase == "verified") == (value.PagesCopied == value.TotalPages))
            {
                stop.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.Database.BackupAsync(path, progress: progress, cancellationToken: stop.Token));
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(host.Root, ".qedge-backup-*"));
        var retry = await host.Database.BackupAsync(path, cancellationToken: Token);
        Assert.True(retry.Verified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unsupported_modes_create_nothing(bool memory)
    {
        var host = await EdgeTestHost.StartAsync(edge => edge.AddSqlite(o =>
        {
            o.DatabaseName = memory ? ":memory:" : "rollback.db";
            o.JournalMode = memory ? SqliteJournalMode.Wal : SqliteJournalMode.Delete;
        }).UseSqliteNative(), Token);
        await using var scope = host.ConfigureAwait(false);
        var path = Path.Combine(host.Root, "copy.db");
        await Assert.ThrowsAsync<NotSupportedException>(() => host.Database.BackupAsync(path, cancellationToken: Token));
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(host.Root, ".qedge-backup-*"));
    }

    [Fact]
    public async Task Independent_integrity_check_rejects_invalid_rows_before_publication()
    {
        var host = await EdgeTestHost.StartAsync(cancellationToken: Token);
        await using var scope = host.ConfigureAwait(false);
        using var writer = await host.Database.OpenConnectionAsync(Token);
        await writer.ExecuteAsync("""
            CREATE TABLE payload(x INTEGER CHECK (x > 0));
            PRAGMA ignore_check_constraints=ON;
            INSERT INTO payload VALUES(-1);
            PRAGMA ignore_check_constraints=OFF;
            """, cancellationToken: Token);
        Assert.Equal(-1, await writer.ScalarAsync<int>("SELECT x FROM payload", cancellationToken: Token));
        Assert.Equal(0, await writer.ScalarAsync<int>("PRAGMA ignore_check_constraints", cancellationToken: Token));
        Assert.NotEqual("ok", await writer.ScalarAsync<string>("PRAGMA integrity_check", cancellationToken: Token));
        var path = Path.Combine(host.Root, "copy.db");
        var error = await Assert.ThrowsAsync<EdgeBackupException>(() =>
            host.Database.BackupAsync(path, cancellationToken: Token));
        Assert.Equal(EdgeErrorCode.DatabaseBackupFailed, error.Code);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(host.Root, ".qedge-backup-*"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public async Task Existing_names_and_last_instant_competitors_are_preserved(string suffix)
    {
        var host = await EdgeTestHost.StartAsync(cancellationToken: Token);
        await using var scope = host.ConfigureAwait(false);
        await SeedAsync(host.Database, Token);
        var path = Path.Combine(host.Root, "copy.db");
        var progress = new BackupProgress(value =>
        {
            if (value.PagesCopied == value.TotalPages)
            {
                File.WriteAllText(path + suffix, "winner");
            }
        });
        await Assert.ThrowsAsync<EdgeBackupException>(() =>
            host.Database.BackupAsync(path, progress: progress, cancellationToken: Token));
        await Assert.ThrowsAsync<EdgeBackupException>(() => host.Database.BackupAsync(path, cancellationToken: Token));
        Assert.Equal("winner", await File.ReadAllTextAsync(path + suffix, Token));
        Assert.Empty(Directory.GetFiles(host.Root, ".qedge-backup-*"));
    }

    [Fact]
    public async Task Rejects_source_alias_sidecar_and_missing_directory_without_disclosing_path()
    {
        var host = await EdgeTestHost.StartAsync(cancellationToken: Token);
        await using var scope = host.ConfigureAwait(false);
        foreach (var path in new[] { host.Database.Path, Path.Combine(host.Root, ".", "test.db"),
            host.Database.Path + "-journal", Path.Combine(host.Root, "missing", "private.db") })
        {
            var ex = await Assert.ThrowsAsync<EdgeBackupException>(() => host.Database.BackupAsync(path, cancellationToken: Token));
            Assert.DoesNotContain(host.Root, ex.ToString(), StringComparison.Ordinal);
        }

        if (OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<EdgeBackupException>(() =>
                host.Database.BackupAsync(host.Database.Path + "-journal.", cancellationToken: Token));
        }

        Assert.Empty(Directory.GetFiles(host.Root, ".qedge-backup-*"));
    }

    [Theory]
    [InlineData("sleep")]
    [InlineData("dispose")]
    [InlineData("stop")]
    public async Task Shutdown_cancels_an_active_backup_and_excludes_a_second_copy(string action)
    {
        var host = await EdgeTestHost.StartAsync(edge => edge.UseSqliteNative().AddSqlite(o => o.DatabaseName = "test.db")
            .AddSqlite("first", o => o.DatabaseName = "first.db"), Token);
        var first = host.Services.GetRequiredKeyedService<IEdgeDatabase>("first");
        await using var scope = host.ConfigureAwait(false);
        await SeedAsync(first, Token);
        var path = Path.Combine(host.Root, "copy.db");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var progress = new BackupProgress(_ =>
        {
            started.TrySetResult();
            resume.Wait(TimeSpan.FromSeconds(10), Token);
        });
        var backup = first.BackupAsync(path, progress: progress, cancellationToken: Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Assert.ThrowsAsync<EdgeBackupException>(() => first.BackupAsync(path, cancellationToken: Token));
        var signal = Task.CompletedTask;
        if (action == "dispose")
        {
            ((EdgeDatabase)first).Dispose();
        }
        else
        {
            signal = action == "sleep" ? host.Lifecycle.RaiseSleepingAsync(Token) : host.Lifecycle.RaiseStoppingAsync(Token);
        }

        Task<SqliteBackupResult>? concurrent = action == "dispose" ? null
            : host.Database.BackupAsync(Path.Combine(host.Root, "other.db"), cancellationToken: Token);
        resume.Set();
        if (concurrent is not null)
        {
            await Assert.ThrowsAsync<EdgeBackupException>(() => concurrent);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup);
        await signal.ConfigureAwait(true);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(host.Root, ".qedge-backup-*"));
        if (action == "sleep")
        {
            await Assert.ThrowsAsync<EdgeBackupException>(() => first.BackupAsync(path, cancellationToken: Token));
            await host.Lifecycle.RaiseResumedAsync(Token);
            await first.BackupAsync(path, cancellationToken: Token);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Native_destination_lock_has_cancellable_bounded_retries(bool cancel)
    {
        var host = await EdgeTestHost.StartAsync(cancellationToken: Token);
        await using var scope = host.ConfigureAwait(false);
        await SeedAsync(host.Database, Token);
        using var reader = await host.Database.OpenConnectionAsync(Token);
        var settings = new SqliteConnectionStringBuilder { DataSource = Path.Combine(host.Root, "busy.db"), Pooling = false };
        using var writer = new SqliteConnection(settings.ToString());
        using var blocker = new SqliteConnection(settings.ToString());
        writer.Open();
        blocker.Open();
        await writer.ExecuteAsync("PRAGMA busy_timeout=0", cancellationToken: Token);
        using var transaction = blocker.BeginTransaction();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (cancel)
        {
            stop.CancelAfter(80);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Run(() => BackupFile.Copy(reader, writer, null, stop.Token), Token));
        }
        else
        {
            var error = Assert.Throws<EdgeBackupException>(() => BackupFile.Copy(reader, writer, null, Token));
            Assert.Equal(raw.SQLITE_BUSY, error.SqliteErrorCode);
        }

        transaction.Rollback();
        Assert.True(BackupFile.Copy(reader, writer, null, Token) > 0);
    }

    [Fact]
    public async Task Full_destination_surfaces_a_typed_error()
    {
        var host = await EdgeTestHost.StartAsync(cancellationToken: Token);
        await using var scope = host.ConfigureAwait(false);
        await SeedAsync(host.Database, Token);
        using var reader = await host.Database.OpenConnectionAsync(Token);
        using var writer = new SqliteConnection("Data Source=:memory:");
        writer.Open();
        await writer.ExecuteAsync("PRAGMA max_page_count=1", cancellationToken: Token);
        var error = Assert.Throws<EdgeBackupException>(() => BackupFile.Copy(reader, writer, null, Token));
        Assert.Equal(raw.SQLITE_FULL, error.SqliteErrorCode);
    }
}
