using System.Runtime.Versioning;
using PaperlessAgent.Host.Platform;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Platform;

/// <summary>The exit handshake the installer and updater use to stop a running agent.</summary>
[SupportedOSPlatform("windows")]
public sealed class InstanceSignalsTests
{
    private static (string Instance, string Exit) UniqueNames()
    {
        var id = Guid.NewGuid().ToString("N");
        return ($@"Local\PaperlessAgentTest-Instance-{id}", $@"Local\PaperlessAgentTest-Exit-{id}");
    }

    /// <summary>Plays the running tray app: holds the mutex until the exit event is set.</summary>
    private static Thread StartFakeInstance(string instanceName, string exitName, ManualResetEventSlim ready, Action? onExit = null, bool honourExit = true)
    {
        var thread = new Thread(() =>
        {
            using var mutex = new Mutex(initiallyOwned: true, instanceName, out _);
            using var exit = new EventWaitHandle(false, EventResetMode.AutoReset, exitName);
            ready.Set();
            if (honourExit)
            {
                exit.WaitOne(TimeSpan.FromSeconds(30));
                onExit?.Invoke();
                mutex.ReleaseMutex();
            }
            else
            {
                Thread.Sleep(TimeSpan.FromSeconds(2));
                mutex.ReleaseMutex();
            }
        })
        { IsBackground = true };
        thread.Start();
        return thread;
    }

    [WindowsFact]
    public void NoRunningInstanceIsAnImmediateSuccess()
    {
        var (instance, exit) = UniqueNames();
        Assert.True(InstanceSignals.RequestExit(TimeSpan.FromSeconds(1), instance, exit));
    }

    [WindowsFact]
    public void RunningInstanceIsAskedToQuitAndAwaited()
    {
        var (instance, exit) = UniqueNames();
        using var ready = new ManualResetEventSlim();
        var exited = false;
        var thread = StartFakeInstance(instance, exit, ready, () => exited = true);
        Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(InstanceSignals.RequestExit(TimeSpan.FromSeconds(10), instance, exit));
        Assert.True(exited);
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
    }

    [WindowsFact]
    public void InstanceThatDiesWithoutReleasingCountsAsExited()
    {
        var (instance, exit) = UniqueNames();
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            var mutex = new Mutex(initiallyOwned: true, instance, out _);
            using var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, exit);
            ready.Set();
            exitEvent.WaitOne(TimeSpan.FromSeconds(30));
            // Thread ends while owning the mutex: abandoned.
            GC.KeepAlive(mutex);
        })
        { IsBackground = true };
        thread.Start();
        Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(InstanceSignals.RequestExit(TimeSpan.FromSeconds(10), instance, exit));
    }

    [WindowsFact]
    public void InstanceThatIsStillStartingIsSignalledOnceItListens()
    {
        var (instance, exit) = UniqueNames();
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            using var mutex = new Mutex(initiallyOwned: true, instance, out _);
            ready.Set();
            Thread.Sleep(700); // starting up: no exit event yet
            using var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, exit);
            if (exitEvent.WaitOne(TimeSpan.FromSeconds(10)))
            {
                mutex.ReleaseMutex();
            }
        })
        { IsBackground = true };
        thread.Start();
        Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(InstanceSignals.RequestExit(TimeSpan.FromSeconds(10), instance, exit));
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
    }

    [WindowsFact]
    public void InstanceThatDoesNotQuitInTimeIsReported()
    {
        var (instance, exit) = UniqueNames();
        using var ready = new ManualResetEventSlim();
        var thread = StartFakeInstance(instance, exit, ready, honourExit: false);
        Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));

        Assert.False(InstanceSignals.RequestExit(TimeSpan.FromMilliseconds(200), instance, exit));
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
    }

    /// <summary>A copy of ping.exe under a unique path: the only process running that executable.</summary>
    private static (string Path, System.Diagnostics.Process Process, TempDirectory Dir) StartCopiedPing(int seconds)
    {
        var dir = new TempDirectory();
        var exe = dir.Combine("agent-" + Guid.NewGuid().ToString("N")[..8] + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, $"-n {seconds} 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        return (exe, process, dir);
    }

    [WindowsFact]
    public void WaitsUntilTheProcessHasEnded()
    {
        var (exe, process, dir) = StartCopiedPing(2);
        using (dir)
        using (process)
        {
            _ = process.StandardOutput.ReadToEndAsync();

            Assert.True(InstanceSignals.WaitForOtherProcesses(exe, TimeSpan.FromSeconds(20)));
            Assert.True(process.HasExited);
        }
    }

    [WindowsFact]
    public void ProcessThatKeepsRunningIsReported()
    {
        var (exe, process, dir) = StartCopiedPing(30);
        using (dir)
        using (process)
        {
            try
            {
                Assert.False(InstanceSignals.WaitForOtherProcesses(exe, TimeSpan.FromMilliseconds(300)));
                Assert.False(process.HasExited);
            }
            finally
            {
                process.Kill();
                process.WaitForExit();
            }
        }
    }

    [WindowsFact]
    public void ProcessesOfOtherExecutablesAreIgnored()
    {
        var (exe, process, dir) = StartCopiedPing(30);
        using var otherDir = new TempDirectory();
        using (dir)
        using (process)
        {
            try
            {
                // Same file name, other installation (another user's agent): not ours to wait for.
                var other = otherDir.Combine(Path.GetFileName(exe));
                Assert.True(InstanceSignals.WaitForOtherProcesses(other, TimeSpan.FromMilliseconds(300)));
            }
            finally
            {
                process.Kill();
                process.WaitForExit();
            }
        }
    }
}
