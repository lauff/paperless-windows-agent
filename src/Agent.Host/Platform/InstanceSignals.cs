using System.Runtime.Versioning;

namespace PaperlessAgent.Host.Platform;

/// <summary>
/// Named kernel objects shared by the running tray app and helper invocations of the same
/// executable (second start, installer, updater). The instance mutex and the exit event live in
/// the global namespace, qualified by the user's SID: Windows Installer runs custom actions
/// outside the user's logon session, and must still reach that user's agent (and only theirs).
/// </summary>
[SupportedOSPlatform("windows")]
public static class InstanceSignals
{
    private static readonly string UserKey =
        System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;

    /// <summary>Held by the running instance for its whole lifetime (one instance per user).</summary>
    public static string InstanceName { get; } = $@"Global\PaperlessAgent-Instance-{UserKey}";

    /// <summary>Set by a second start in the same session: the running instance shows its folder window.</summary>
    public const string ShowEventName = @"Local\PaperlessAgent-Show";

    /// <summary>Set by the installer or updater (<c>--exit</c>): the running instance quits.</summary>
    public static string ExitEventName { get; } = $@"Global\PaperlessAgent-Exit-{UserKey}";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Asks a running instance to quit and waits until it has released its instance mutex.
    /// Returns true when no instance runs any more, false when it is still running after
    /// <paramref name="timeout"/>.
    /// </summary>
    public static bool RequestExit(TimeSpan timeout) => RequestExit(timeout, InstanceName, ExitEventName);

    /// <summary>As <see cref="RequestExit(TimeSpan)"/> with explicit object names (tests).</summary>
    public static bool RequestExit(TimeSpan timeout, string instanceName, string exitEventName)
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
