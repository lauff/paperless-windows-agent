using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace PaperlessAgent.Core.Platform;

/// <summary>Whether the current internet connection is metered (mobile data, metered Wi-Fi).</summary>
public interface IMeteredNetwork
{
    bool IsMetered { get; }
}

public static class MeteredNetwork
{
    public static IMeteredNetwork ForCurrentOs() =>
        OperatingSystem.IsWindows() ? new WindowsMeteredNetwork() : new NeverMetered();

    private sealed class NeverMetered : IMeteredNetwork
    {
        public bool IsMetered => false;
    }
}

/// <summary>
/// Reads the connection cost via <c>INetworkCostManager</c> (Network List Manager). The value is
/// cached for a minute; on any COM error the connection counts as not metered.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsMeteredNetwork : IMeteredNetwork
{
    private const uint CostFixed = 0x2;
    private const uint CostVariable = 0x4;
    private const uint CostOverDataLimit = 0x10000;
    private const uint CostRoaming = 0x40000;
    private static readonly Guid NetworkListManagerClsid = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
    private static readonly StrategyBasedComWrappers ComWrappers = new();
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;
    private bool _metered;

    public WindowsMeteredNetwork(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public bool IsMetered
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (now - _checkedAt > TimeSpan.FromMinutes(1))
                {
                    _metered = ReadCost() is { } cost && IsMeteredCost(cost);
                    _checkedAt = now;
                }

                return _metered;
            }
        }
    }

    /// <summary>Maps an <c>NLM_CONNECTION_COST</c> value.</summary>
    public static bool IsMeteredCost(uint cost) => (cost & (CostFixed | CostVariable | CostOverDataLimit | CostRoaming)) != 0;

    /// <summary>The raw <c>NLM_CONNECTION_COST</c>, or null if it cannot be read.</summary>
    public static uint? ReadCost() => ReadCost(out _);

    /// <summary>As <see cref="ReadCost()"/>; <paramref name="hresult"/> tells why it failed (diagnostics).</summary>
    public static uint? ReadCost(out int hresult)
    {
        uint? result = null;
        var hr = unchecked((int)0x80004005); // E_FAIL until known
        // A dedicated MTA thread: the caller may be an STA UI thread or a thread without COM.
        var thread = new Thread(() =>
        {
            var init = CoInitializeEx(0, 0 /* COINIT_MULTITHREADED */);
            try
            {
                var iid = typeof(INetworkCostManager).GUID;
                // The Network List Manager may live out of process: CLSCTX_ALL.
                hr = CoCreateInstance(NetworkListManagerClsid, 0, 0x17 /* CLSCTX_ALL */, iid, out var pointer);
                if (hr != 0 || pointer == 0)
                {
                    return;
                }

                try
                {
                    var manager = (INetworkCostManager)ComWrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.None);
                    hr = manager.GetCost(out var cost, 0);
                    if (hr == 0)
                    {
                        result = cost;
                    }
                }
                finally
                {
                    Marshal.Release(pointer);
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                hr = ex.HResult;
            }
            finally
            {
                if (init >= 0)
                {
                    CoUninitialize();
                }
            }
        })
        {
            IsBackground = true,
            Name = "NetworkCost",
        };
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(5));
        hresult = hr;
        return result;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint pointer);
}

/// <summary>First method of <c>INetworkCostManager</c> (netlistmgr.h); later methods are not used.</summary>
[GeneratedComInterface]
[Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface INetworkCostManager
{
    [PreserveSig]
    int GetCost(out uint cost, nint destination);
}
