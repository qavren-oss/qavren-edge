using Foundation;
using Microsoft.Maui.LifecycleEvents;
using Qavren.Edge.Hosting;
using Qavren.Edge.Lifecycle;
using UIKit;

namespace Qavren.Edge.Maui;

internal static class AppleLifecycleBridge
{
    private static NSObject? _memoryWarningToken;
    private static NSObject? _backgroundToken;
    private static NSObject? _foregroundToken;
    private static bool _sleeping;

    internal static void Configure(ILifecycleBuilder events) => events.AddiOS(ios => ios
        .FinishedLaunching((_, _) =>
        {
            Resolve<IEdgeHost>()?.Start();

            // There is no DidReceiveMemoryWarning delegate on IiOSLifecycleBuilder and
            // MauiUIApplicationDelegate exports none, so subscribe to UIKit directly.
            _memoryWarningToken ??= UIApplication.Notifications.ObserveDidReceiveMemoryWarning(
                (_, _) => Raise(l => l.RaiseMemoryPressureAsync(EdgeMemoryPressure.Critical)));

            // Scene-based apps bypass the application delegate's background and foreground
            // callbacks. Observe the app as a whole so a second window cannot double-dispatch.
            _backgroundToken ??= UIApplication.Notifications.ObserveDidEnterBackground(
                (_, _) => SleepInsideBackgroundTask());
            _foregroundToken ??= UIApplication.Notifications.ObserveWillEnterForeground((_, _) =>
            {
                // UIKit also posts this on the first scene connection.
                if (_sleeping)
                {
                    _sleeping = false;
                    Raise(l => l.RaiseResumedAsync());
                }
            });

            return true;
        })
        .WillTerminate(_ =>
        {
            _sleeping = false;
            _backgroundToken?.Dispose();
            _backgroundToken = null;
            _foregroundToken?.Dispose();
            _foregroundToken = null;
            _memoryWarningToken?.Dispose();
            _memoryWarningToken = null;
            Raise(l => l.RaiseStoppingAsync());
        }));

    /// <summary>
    /// Window.Backgrounding carries no deferral (BackgroundingEventArgs has only State), so the
    /// bridge takes its own background task to give the WAL checkpoint time to finish.
    /// </summary>
    private static void SleepInsideBackgroundTask()
    {
        // UIKit delivers both application notifications on the main thread.
        if (_sleeping)
        {
            return;
        }

        _sleeping = true;
        var application = UIApplication.SharedApplication;
        var taskId = UIApplication.BackgroundTaskInvalid;
        taskId = application.BeginBackgroundTask("qavren-edge-sleep", () => application.EndBackgroundTask(taskId));

        try
        {
            Raise(l => l.RaiseSleepingAsync());
        }
        finally
        {
            application.EndBackgroundTask(taskId);
        }
    }

    private static T? Resolve<T>() where T : class
        => IPlatformApplication.Current?.Services.GetService<T>();

    private static void Raise(Func<IEdgeLifecycle, Task> raise)
    {
        var lifecycle = Resolve<IEdgeLifecycle>();
        if (lifecycle is not null)
        {
            raise(lifecycle).GetAwaiter().GetResult();
        }
    }
}
