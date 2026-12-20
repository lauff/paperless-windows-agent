using System.Runtime.Versioning;

namespace PaperlessAgent.Host.Platform;

/// <summary>
/// Named kernel objects shared by the running tray app and helper invocations of the same
/// executable (second start, installer, updater). All names live in the session-local namespace.
/// </summary>
[SupportedOSPlatform("windows")]
public static class InstanceSignals
{
    /// <summary>Held by the running instance for its whole lifetime.</summary>
    public const string InstanceName = @"Local\PaperlessAgent-Instance";

    /// <summary>Set by a second start: the running instance shows its folder window.</summary>
    public const string ShowEventName = @"Local\PaperlessAgent-Show";

    /// <summary>Set by the installer or updater (<c>--exit</c>): the running instance quits.</summary>
    public const string ExitEventName = @"Local\PaperlessAgent-Exit";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Asks a running instance to quit and waits until it has released its instance mutex.
    /// Returns true when no instance runs any more, false when it is still running after
    /// <paramref name="timeout"/>.
    /// </summary>
    public static bool RequestExit(TimeSpan timeout, string instanceName = InstanceName, string exitEventName = ExitEventName)
    {
        if (!Mutex.TryOpenExisting(instanceName, out var instance))
        {
            return true;
        }

        using (instance)
        {
            // An instance that is still starting holds the mutex before it creates the exit
            // event, so keep signalling until it quits or the time is up.
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                if (EventWaitHandle.TryOpenExisting(exitEventName, out var exit))
                {
                    using (exit)
                    {
                        exit.Set();
                    }
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return false;
                }

                try
                {
                    if (instance.WaitOne(remaining < PollInterval ? remaining : PollInterval))
                    {
                        instance.ReleaseMutex();
                        return true;
                    }
                }
                catch (AbandonedMutexException)
                {
                    // The instance ended without releasing the mutex: that is an exit too.
                    instance.ReleaseMutex();
                    return true;
                }
            }
        }
    }
}
