using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Qavren.Edge.Lifecycle;
using Xunit;

namespace Qavren.Edge.Core.Tests;

public class LifecycleHubTests
{
    private sealed class BlockingObserver(Task task) : EdgeLifecycleObserver
    {
        public override Task OnSleepingAsync(CancellationToken cancellationToken) => task;
    }

    private sealed class TokenObserver(List<bool> cancellations) : EdgeLifecycleObserver
    {
        public override Task OnSleepingAsync(CancellationToken cancellationToken)
        {
            cancellations.Add(cancellationToken.IsCancellationRequested);
            return Task.CompletedTask;
        }
    }

    private sealed class CallbackObserver(Action callback) : EdgeLifecycleObserver
    {
        public override Task OnSleepingAsync(CancellationToken cancellationToken)
        {
            cancellationToken.Register(callback);
            return new TaskCompletionSource().Task;
        }
    }

    private sealed class OtherEventsBlockingObserver(Task task) : EdgeLifecycleObserver
    {
        public override Task OnResumedAsync(CancellationToken cancellationToken) => task;

        public override Task OnStoppingAsync(CancellationToken cancellationToken) => task;
    }

    private sealed class ExceptionLogger : ILogger<EdgeLifecycleHub>
    {
        public TaskCompletionSource<Exception> Exception { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                Exception.TrySetResult(exception);
            }
        }
    }

    private sealed class Recorder(List<string> log, string name, bool throwOnSleeping = false)
        : EdgeLifecycleObserver
    {
        public override Task OnSleepingAsync(CancellationToken cancellationToken)
        {
            log.Add(name + ":sleeping");
            return throwOnSleeping
                ? Task.FromException(new InvalidOperationException("boom"))
                : Task.CompletedTask;
        }

        public override Task OnMemoryPressureAsync(EdgeMemoryPressure level, CancellationToken cancellationToken)
        {
            log.Add($"{name}:memory:{level}");
            return Task.CompletedTask;
        }
    }

    private static EdgeLifecycleHub Create(IEnumerable<IEdgeLifecycleObserver> observers, int capacity = 64)
        => new(
            observers,
            Options.Create(new EdgeOptions { LifecycleHistoryCapacity = capacity }),
            NullLogger<EdgeLifecycleHub>.Instance,
            TimeProvider.System);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sleeping_CancellationCallbackCannotHoldOrFaultTheHub(bool throws)
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new ExceptionLogger();
        var clock = new FakeTimeProvider();
        var cancellations = new List<bool>();
        var hub = new EdgeLifecycleHub(
            [new CallbackObserver(Callback), new TokenObserver(cancellations)],
            Options.Create(new EdgeOptions()),
            logger,
            clock);

        void Callback()
        {
            entered.SetResult();
            if (throws)
            {
                throw new InvalidOperationException("callback");
            }

            gate.Wait();
        }

        var sleeping = hub.RaiseSleepingAsync(TestContext.Current.CancellationToken);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(4));
            await sleeping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal([true], cancellations);
            Assert.Equal(1, hub.RecentEvents[0].ObserverFailures);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            if (throws)
            {
                await logger.Exception.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task Sleeping_InfiniteTimeoutWaitsForObserver()
    {
        var clock = new FakeTimeProvider();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new EdgeLifecycleHub(
            [new BlockingObserver(blocked.Task)],
            Options.Create(new EdgeOptions { SleepTimeout = Timeout.InfiniteTimeSpan }),
            NullLogger<EdgeLifecycleHub>.Instance,
            clock);

        var sleeping = hub.RaiseSleepingAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.False(sleeping.IsCompleted);
        blocked.SetResult();
        await sleeping.ConfigureAwait(true);
    }

    [Fact]
    public async Task ResumingAndStopping_AreNotCutOffBySleepDeadline()
    {
        var clock = new FakeTimeProvider();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new EdgeLifecycleHub(
            [new OtherEventsBlockingObserver(blocked.Task)],
            Options.Create(new EdgeOptions()),
            NullLogger<EdgeLifecycleHub>.Instance,
            clock);

        var resuming = hub.RaiseResumedAsync(TestContext.Current.CancellationToken);
        var stopping = hub.RaiseStoppingAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(resuming.IsCompleted);
        Assert.False(stopping.IsCompleted);
        blocked.SetResult();
        await Task.WhenAll(resuming, stopping);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(int.MaxValue + 1L)]
    public void SleepTimeout_RejectsInvalidDurations(long milliseconds)
    {
        var options = new EdgeOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => options.SleepTimeout = TimeSpan.FromMilliseconds(milliseconds));
    }

    [Fact]
    public async Task Sleeping_CallerCancellationStopsWaitingAndReachesLaterObservers()
    {
        using var cancellation = new CancellationTokenSource();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellations = new List<bool>();
        var hub = Create([new BlockingObserver(blocked.Task), new TokenObserver(cancellations)]);
        var sleeping = hub.RaiseSleepingAsync(cancellation.Token);
        try
        {
            await cancellation.CancelAsync();
            Assert.Same(sleeping, await Task.WhenAny(sleeping, Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)));
            await sleeping.ConfigureAwait(true);
            Assert.Equal([true], cancellations);
        }
        finally
        {
            blocked.TrySetResult();
            await sleeping.ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task Sleeping_LogsExceptionFromObserverAfterDeadline()
    {
        var clock = new FakeTimeProvider();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new ExceptionLogger();
        var hub = new EdgeLifecycleHub(
            [new BlockingObserver(blocked.Task)],
            Options.Create(new EdgeOptions()),
            logger,
            clock);
        var sleeping = hub.RaiseSleepingAsync(TestContext.Current.CancellationToken);
        var failure = new InvalidOperationException("late failure");
        try
        {
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.Same(sleeping, await Task.WhenAny(sleeping, Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)));
            await sleeping.ConfigureAwait(true);
            blocked.SetException(failure);
            Assert.Same(failure, await logger.Exception.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        }
        finally
        {
            blocked.TrySetResult();
            await sleeping.ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task Sleeping_DeadlineStopsWaitingAndInvokesLaterObservers()
    {
        var clock = new FakeTimeProvider();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new List<string>();
        var cancellations = new List<bool>();
        var hub = new EdgeLifecycleHub(
            [new BlockingObserver(blocked.Task), new Recorder(log, "later"), new TokenObserver(cancellations)],
            Options.Create(new EdgeOptions()),
            NullLogger<EdgeLifecycleHub>.Instance,
            clock);

        var sleeping = hub.RaiseSleepingAsync(TestContext.Current.CancellationToken);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(4));
            Assert.Same(sleeping, await Task.WhenAny(sleeping, Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)));
            await sleeping.ConfigureAwait(true);
            Assert.Equal(["later:sleeping"], log);
            Assert.Equal([true], cancellations);
            Assert.Equal(1, hub.RecentEvents[0].ObserverFailures);
        }
        finally
        {
            blocked.TrySetResult();
            await sleeping.ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task Observers_RunInRegistrationOrder()
    {
        var log = new List<string>();
        var hub = Create([new Recorder(log, "a"), new Recorder(log, "b"), new Recorder(log, "c")]);

        await hub.RaiseSleepingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["a:sleeping", "b:sleeping", "c:sleeping"], log);
    }

    [Fact]
    public async Task ThrowingObserver_IsIsolatedAndRemainingObserversStillRun()
    {
        var log = new List<string>();
        var hub = Create([new Recorder(log, "a", throwOnSleeping: true), new Recorder(log, "b")]);

        await hub.RaiseSleepingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["a:sleeping", "b:sleeping"], log);
        Assert.Equal(1, hub.RecentEvents[0].ObserverFailures);
    }

    [Fact]
    public async Task MemoryPressure_PassesLevelThroughAndIsRecorded()
    {
        var log = new List<string>();
        var hub = Create([new Recorder(log, "a")]);

        await hub.RaiseMemoryPressureAsync(EdgeMemoryPressure.Critical, TestContext.Current.CancellationToken);

        Assert.Equal(["a:memory:Critical"], log);
        var record = hub.RecentEvents[0];
        Assert.Equal(EdgeLifecycleEventKind.MemoryPressure, record.Kind);
        Assert.Equal(EdgeMemoryPressure.Critical, record.Level);
    }

    [Fact]
    public async Task History_IsMostRecentFirstAndCapped()
    {
        var hub = Create([], capacity: 2);

        await hub.RaiseSleepingAsync(TestContext.Current.CancellationToken);
        await hub.RaiseResumedAsync(TestContext.Current.CancellationToken);
        await hub.RaiseStoppingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, hub.RecentEvents.Count);
        Assert.Equal(EdgeLifecycleEventKind.Stopping, hub.RecentEvents[0].Kind);
        Assert.Equal(EdgeLifecycleEventKind.Resumed, hub.RecentEvents[1].Kind);
    }
}
