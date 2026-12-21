using System.Diagnostics;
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
    public static bool RequestExit(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        if (!RequestExit(timeout, InstanceName, ExitEventName))
        {
            return false;
        }

        // The instance releases its mutex shortly before its process ends. The installer replaces
        // the executable right after this returns, so wait for the process itself as well.
        var remaining = deadline - DateTime.UtcNow;
        return Environment.ProcessPath is not { } path
            || WaitForOtherProcesses(path, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
    }

    /// <summary>
    /// Waits until no other process runs the executable at <paramref name="executablePath"/>.
    /// Processes whose path cannot be read (other users) are not this user's agent and are ignored.
    /// </summary>
    public static bool WaitForOtherProcesses(string executablePath, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(executablePath);
        var deadline = DateTime.UtcNow + timeout;
        var self = Environment.ProcessId;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executablePath)))
        {
            using (process)
            {
                if (process.Id == self || !SamePath(process, executablePath))
                {
                    continue;
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !process.WaitForExit(remaining))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool SamePath(Process process, string executablePath)
    {
        try
        {
            return process.MainModule?.FileName is { } path
                && string.Equals(Path.GetFullPath(path), Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Access denied (another user's process) or the process has just ended.
            return false;
        }
    }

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
