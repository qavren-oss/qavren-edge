using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Qavren.Edge.Lifecycle;

/// <summary>
/// Default <see cref="IEdgeLifecycle"/>. Observers run sequentially in registration order,
/// each inside its own try/catch, so a throwing observer never reaches the raiser and never
/// stops the ones behind it.
/// </summary>
public sealed class EdgeLifecycleHub : IEdgeLifecycle
{
    private readonly IReadOnlyList<IEdgeLifecycleObserver> _observers;
    private readonly ILogger<EdgeLifecycleHub> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly int _capacity;
    private readonly TimeSpan _sleepTimeout;
    private readonly Lock _gate = new();
    private readonly LinkedList<EdgeLifecycleRecord> _history = new();

    // CA1848: the plan's inline LogDebug/LogError calls are errors under this repo's
    // TreatWarningsAsErrors + latest-recommended analysis level. LoggerMessage.Define keeps the
    // plan's exact event ids, levels and message templates while staying allocation-free and AOT-safe.
    private static readonly Action<ILogger, EdgeLifecycleEventKind, EdgeMemoryPressure?, Exception?> s_raised =
        LoggerMessage.Define<EdgeLifecycleEventKind, EdgeMemoryPressure?>(
            LogLevel.Debug,
            EdgeEventIds.LifecycleRaised,
            "Lifecycle {Kind} raised ({Level}).");

    private static readonly Action<ILogger, string?, EdgeLifecycleEventKind, Exception?> s_observerFailed =
        LoggerMessage.Define<string?, EdgeLifecycleEventKind>(
            LogLevel.Error,
            EdgeEventIds.LifecycleObserverFailed,
            "Lifecycle observer {Observer} threw handling {Kind}.");

    private static readonly Action<ILogger, string?, Exception?> s_observerCutOff =
        LoggerMessage.Define<string?>(
            LogLevel.Warning,
            EdgeEventIds.LifecycleObserverCutOff,
            "Stopped waiting for sleeping observer {Observer}.");

    /// <summary>Creates the hub over the DI-registered observers.</summary>
    public EdgeLifecycleHub(
        IEnumerable<IEdgeLifecycleObserver> observers,
        IOptions<EdgeOptions> options,
        ILogger<EdgeLifecycleHub> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(observers);
        ArgumentNullException.ThrowIfNull(options);

        _observers = [.. observers];
        _logger = logger;
        _timeProvider = timeProvider;
        _capacity = Math.Max(1, options.Value.LifecycleHistoryCapacity);
        _sleepTimeout = options.Value.SleepTimeout;
    }

    /// <inheritdoc />
    public IReadOnlyList<EdgeLifecycleRecord> RecentEvents
    {
        get
        {
            lock (_gate)
            {
                return [.. _history];
            }
        }
    }

    /// <inheritdoc />
    public Task RaiseSleepingAsync(CancellationToken cancellationToken = default)
        => RaiseAsync(EdgeLifecycleEventKind.Sleeping, null, static (o, _, ct) => o.OnSleepingAsync(ct), cancellationToken);

    /// <inheritdoc />
    public Task RaiseResumedAsync(CancellationToken cancellationToken = default)
        => RaiseAsync(EdgeLifecycleEventKind.Resumed, null, static (o, _, ct) => o.OnResumedAsync(ct), cancellationToken);

    /// <inheritdoc />
    public Task RaiseMemoryPressureAsync(EdgeMemoryPressure level, CancellationToken cancellationToken = default)
        => RaiseAsync(EdgeLifecycleEventKind.MemoryPressure, level, static (o, l, ct) => o.OnMemoryPressureAsync(l!.Value, ct), cancellationToken);

    /// <inheritdoc />
    public Task RaiseStoppingAsync(CancellationToken cancellationToken = default)
        => RaiseAsync(EdgeLifecycleEventKind.Stopping, null, static (o, _, ct) => o.OnStoppingAsync(ct), cancellationToken);

    private async Task RaiseAsync(
        EdgeLifecycleEventKind kind,
        EdgeMemoryPressure? level,
        Func<IEdgeLifecycleObserver, EdgeMemoryPressure?, CancellationToken, Task> invoke,
        CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        var failures = 0;
        using var deadline = kind == EdgeLifecycleEventKind.Sleeping && _sleepTimeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource()
            : null;
        using var timerStop = deadline is null ? null : new CancellationTokenSource();
        var timerTask = deadline is null
            ? null
            : CancelAtDeadlineAsync(deadline, started, timerStop!.Token);
        using var linked = kind == EdgeLifecycleEventKind.Sleeping
            ? deadline is null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token)
            : null;
        var observerToken = linked?.Token ?? cancellationToken;
        var cancelled = linked is null ? null : Task.Delay(Timeout.InfiniteTimeSpan, observerToken);

        try
        {
            s_raised(_logger, kind, level, null);

            foreach (var observer in _observers)
            {
                try
                {
                    var task = invoke(observer, level, observerToken);
                    if (cancelled is not null && !task.IsCompleted &&
                        await Task.WhenAny(task, cancelled).ConfigureAwait(false) != task)
                    {
                        failures++;
                        s_observerCutOff(_logger, observer.GetType().FullName, null);
                        _ = ObserveAbandonedAsync(task, observer, kind);
                        continue;
                    }

                    await task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failures++;
                    s_observerFailed(_logger, observer.GetType().FullName, kind, ex);
                }
            }

            var record = new EdgeLifecycleRecord(
                _timeProvider.GetUtcNow(),
                kind,
                level,
                _timeProvider.GetElapsedTime(started),
                failures);

            lock (_gate)
            {
                _history.AddFirst(record);
                while (_history.Count > _capacity)
                {
                    _history.RemoveLast();
                }
            }
        }
        finally
        {
            if (timerStop is not null)
            {
                await timerStop.CancelAsync().ConfigureAwait(false);
                await timerTask!.ConfigureAwait(false);
            }
        }
    }

    private async Task CancelAtDeadlineAsync(CancellationTokenSource deadline, long started, CancellationToken stop)
    {
        var maxDelay = TimeSpan.FromDays(40);
        try
        {
            while (true)
            {
                var remaining = _sleepTimeout - _timeProvider.GetElapsedTime(started);
                if (remaining < TimeSpan.FromMilliseconds(1))
                {
                    await deadline.CancelAsync().ConfigureAwait(false);
                    return;
                }

                await Task.Delay(remaining > maxDelay ? maxDelay : remaining, _timeProvider, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task ObserveAbandonedAsync(Task task, IEdgeLifecycleObserver observer, EdgeLifecycleEventKind kind)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            s_observerFailed(_logger, observer.GetType().FullName, kind, ex);
        }
    }
}
