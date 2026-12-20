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
            if (EventWaitHandle.TryOpenExisting(exitEventName, out var exit))
            {
                using (exit)
                {
                    exit.Set();
                }
            }

            try
            {
                if (!instance.WaitOne(timeout))
                {
                    return false;
                }
            }
            catch (AbandonedMutexException)
            {
                // The instance ended without releasing the mutex: that is an exit too.
            }

            instance.ReleaseMutex();
            return true;
        }
    }
}
