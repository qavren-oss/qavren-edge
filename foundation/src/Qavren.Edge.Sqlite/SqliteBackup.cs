namespace Qavren.Edge.Sqlite;

/// <summary>Snapshot pages transferred. Completion of the task signals publication.</summary>
/// <param name="PagesCopied">Pages copied so far.</param>
/// <param name="TotalPages">Page count pinned by the source read transaction.</param>
public readonly record struct SqliteBackupProgress(int PagesCopied, int TotalPages);

/// <summary>A verified backup published to the requested path.</summary>
/// <param name="SizeBytes">Length of the standalone database file.</param>
/// <param name="Verified">True when schema, user version and integrity checks passed.</param>
public sealed record SqliteBackupResult(long SizeBytes, bool Verified);

/// <summary>A backup failure before publication. Messages omit paths, SQL and key material.</summary>
public sealed class EdgeBackupException : EdgeException
{
    internal EdgeBackupException(string message, int? sqliteErrorCode = null)
        : base(EdgeErrorCode.DatabaseBackupFailed, message) => SqliteErrorCode = sqliteErrorCode;

    /// <summary>The SQLite result code, when available.</summary>
    public int? SqliteErrorCode { get; }
}

/// <summary>Online backups for file-backed Qavren.Edge WAL databases.</summary>
public static class SqliteBackup
{
    /// <summary>
    /// Copy the snapshot pinned by the first read. Writers can continue until the read ends.
    /// The destination must be in an existing, private directory. Existing files are never replaced.
    /// </summary>
    /// <param name="database">The configured EdgeDatabase.</param>
    /// <param name="destinationPath">A new database file. Reserve its sidecar names too.</param>
    /// <param name="destinationKey">Required for encrypted sources and forbidden for plain sources.</param>
    /// <param name="progress">Optional page progress. Callbacks must return promptly.</param>
    /// <param name="cancellationToken">Cancels before publication. Sleeping and stopping also cancel a backup.</param>
    /// <returns>Size and verification outcome after atomic publication.</returns>
    /// <exception cref="EdgeBackupException">The database is busy or publication failed.</exception>
    public static Task<SqliteBackupResult> BackupAsync(
        this IEdgeDatabase database, string destinationPath, SqliteKey? destinationKey = null,
        IProgress<SqliteBackupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (database is not EdgeDatabase edge)
        {
            throw new NotSupportedException("Backup requires a Qavren.Edge SQLite database.");
        }

        return edge.BackupCoreAsync(destinationPath, destinationKey, progress, cancellationToken);
    }
}
