using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PaperlessAgent.Core.Platform;

/// <summary>Power state used to defer background work.</summary>
public interface IPowerStatus
{
    /// <summary>True when Windows battery saver is on.</summary>
    bool BatterySaverOn { get; }
}

public static class PowerStatus
{
    public static IPowerStatus ForCurrentOs() =>
        OperatingSystem.IsWindows() ? new WindowsPowerStatus() : new AlwaysOnPower();

    private sealed class AlwaysOnPower : IPowerStatus
    {
        public bool BatterySaverOn => false;
    }
}

[SupportedOSPlatform("windows")]
public sealed partial class WindowsPowerStatus : IPowerStatus
{
    public bool BatterySaverOn => GetSystemPowerStatus(out var status) && status.SystemStatusFlag == 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);
}

/// <summary>Lowers CPU and I/O priority of the calling thread (Windows background mode).</summary>
public static partial class BackgroundPriority
{
    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const int ThreadModeBackgroundEnd = 0x00020000;

    public static void Enter()
    {
        Thread.CurrentThread.Priority = ThreadPriority.Lowest;
        if (OperatingSystem.IsWindows())
        {
            _ = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);
        }
    }

    public static void Leave()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd);
        }

        Thread.CurrentThread.Priority = ThreadPriority.Normal;
    }

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentThread();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadPriority(IntPtr thread, int priority);
}
