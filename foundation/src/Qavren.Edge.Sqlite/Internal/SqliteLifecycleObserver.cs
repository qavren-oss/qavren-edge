using Microsoft.Data.Sqlite;
using Qavren.Edge.Lifecycle;

namespace Qavren.Edge.Sqlite.Internal;

/// <summary>Spec 8.7: checkpoint on sleep, drop pools under critical memory pressure, clear everything on stop.</summary>
public sealed class SqliteLifecycleObserver(IEnumerable<IEdgeDatabase> databases) : EdgeLifecycleObserver
{
    /// <inheritdoc />
    public override async Task OnSleepingAsync(CancellationToken cancellationToken)
    {
        await PauseBackupsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var database in databases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Run(
                () => database is EdgeDatabase edge
                    ? edge.CheckpointForSleepAsync(cancellationToken)
                    : database.CheckpointAsync(cancellationToken),
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override Task OnResumedAsync(CancellationToken cancellationToken)
    {
        foreach (var database in databases.OfType<EdgeDatabase>())
        {
            database.ResumeBackups();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task OnMemoryPressureAsync(EdgeMemoryPressure level, CancellationToken cancellationToken)
    {
        if (level == EdgeMemoryPressure.Critical)
        {
            SqliteConnection.ClearAllPools();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override async Task OnStoppingAsync(CancellationToken cancellationToken)
    {
        await PauseBackupsAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection.ClearAllPools();
    }

    // Block new copies on every database before waiting on any in-flight reader.
    private Task PauseBackupsAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(databases.OfType<EdgeDatabase>().Select(db => db.PauseBackups())).WaitAsync(cancellationToken);
}
