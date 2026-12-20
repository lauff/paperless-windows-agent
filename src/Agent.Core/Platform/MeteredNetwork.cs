using System.Runtime.InteropServices;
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
    private static readonly Guid IUnknownIid = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid NetworkCostManagerIid = new("DCB00008-570F-4A9B-8D69-199FDBA5723B");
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
    public static uint? ReadCost(out int hresult) => ReadCost(out hresult, out _);

    /// <summary>
    /// As <see cref="ReadCost()"/>; <paramref name="hresult"/> and <paramref name="step"/> tell
    /// which COM call failed and why (diagnostics).
    /// </summary>
    public static uint? ReadCost(out int hresult, out string step)
    {
        uint? result = null;
        var hr = unchecked((int)0x80004005); // E_FAIL until known
        var failedStep = "timeout";
        // A dedicated MTA thread: the caller may be an STA UI thread or a thread without COM.
        var thread = new Thread(() =>
        {
            failedStep = "CoInitializeEx";
            var init = CoInitializeEx(0, 0 /* COINIT_MULTITHREADED */);
            try
            {
                // Activate with IUnknown and query the cost interface afterwards, so a failure
                // tells activation and interface support apart.
                failedStep = "CoCreateInstance";
                hr = CoCreateInstance(NetworkListManagerClsid, 0, 0x17 /* CLSCTX_ALL */, IUnknownIid, out var unknown);
                if (hr != 0 || unknown == 0)
                {
                    return;
                }

                try
                {
                    failedStep = "QueryInterface(INetworkCostManager)";
                    var iid = NetworkCostManagerIid;
                    hr = Marshal.QueryInterface(unknown, in iid, out var manager);
                    if (hr != 0 || manager == 0)
                    {
                        return;
                    }

                    try
                    {
                        failedStep = "GetCost";
                        hr = GetCost(manager, out var cost);
                        if (hr == 0)
                        {
                            result = cost;
                            failedStep = "";
                        }
                    }
                    finally
                    {
                        Marshal.Release(manager);
                    }
                }
                finally
                {
                    Marshal.Release(unknown);
                }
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
        if (!thread.Join(TimeSpan.FromSeconds(5)))
        {
            hresult = unchecked((int)0x800705B4); // ERROR_TIMEOUT
            step = "timeout";
            return null;
        }

        hresult = hr;
        step = failedStep;
        return result;
    }

    /// <summary>
    /// Calls <c>INetworkCostManager::GetCost</c> (vtable slot 3, after the IUnknown methods)
    /// with a null destination, i.e. the cost of the machine's internet connection.
    /// </summary>
    private static unsafe int GetCost(nint manager, out uint cost)
    {
        var vtable = *(nint**)manager;
        var getCost = (delegate* unmanaged[Stdcall]<nint, uint*, nint, int>)vtable[3];
        uint value = 0;
        var hr = getCost(manager, &value, 0);
        cost = value;
        return hr;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint pointer);
}
