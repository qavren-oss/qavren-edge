using Microsoft.Data.Sqlite;
using Qavren.Edge.Sqlite.Internal;

namespace Qavren.Edge.Sqlite;

public sealed partial class EdgeDatabase
{
    private readonly Lock _operationLock = new();
    private CancellationTokenSource? _backup;
    private TaskCompletionSource? _backupFinished;
    private bool _paused;
    private bool _rekeying;
    private bool _disposed;

    internal Task PauseBackups()
    {
        lock (_operationLock)
        {
            _paused = true;
            _backup?.Cancel();
            return _backupFinished?.Task ?? Task.CompletedTask;
        }
    }

    internal void ResumeBackups()
    {
        lock (_operationLock)
        {
            _paused = false;
        }
    }

    internal async Task<SqliteBackupResult> BackupCoreAsync(
        string destination, SqliteKey? key, IProgress<SqliteBackupProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_memoryDataSource is not null || _options.JournalMode != SqliteJournalMode.Wal)
        {
            throw new NotSupportedException("Backup requires a file-backed database in WAL mode.");
        }

        if (IsEncrypted != (key is not null) || key?.ToConnectionStringPassword().Contains('\0') == true)
        {
            throw new EdgeBackupException("Supply a valid destination key only for an encrypted source.");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_operationLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_paused || _rekeying || _backup is not null)
            {
                throw new EdgeBackupException("Backup is unavailable during suspension, key rotation or another backup.");
            }

            _backup = stop;
            _backupFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            var token = stop.Token;
            await _host().EnsureStartedAsync(token).ConfigureAwait(false);
            var source = await GetConnectionStringAsync(token).ConfigureAwait(false);
            return await Task.Run(() => BackupFile.Create(source, destination, key, progress, token), token)
                .ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            stop.Token.ThrowIfCancellationRequested();
            throw new EdgeBackupException("SQLite could not copy or verify the database.", ex.SqliteErrorCode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new EdgeBackupException("Check the destination name, permissions and available storage.");
        }
        finally
        {
            lock (_operationLock)
            {
                _backup = null;
                _backupFinished!.SetResult();
                _backupFinished = null;
                ReleaseIfDisposed();
            }
        }
    }
}
