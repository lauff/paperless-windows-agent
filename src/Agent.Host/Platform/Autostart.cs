using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PaperlessAgent.Host.Platform;

/// <summary>Start at logon (per user, no admin rights; ADR 0001).</summary>
public interface IAutostart
{
    bool IsEnabled { get; }

    void Enable(string executablePath);

    void Disable();
}

/// <summary><c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run\PaperlessAgent</c>.</summary>
[SupportedOSPlatform("windows")]
public sealed class RunKeyAutostart : IAutostart
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "PaperlessAgent";
    private readonly string _keyPath;

    public RunKeyAutostart(string keyPath = RunKeyPath) => _keyPath = keyPath;

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(_keyPath);
            return key?.GetValue(ValueName) is string;
        }
    }

    public string? Command
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(_keyPath);
            return key?.GetValue(ValueName) as string;
        }
    }

    /// <summary>Registers <c>"path" --background</c> so no window appears at logon.</summary>
    public void Enable(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        using var key = Registry.CurrentUser.CreateSubKey(_keyPath, writable: true);
        key.SetValue(ValueName, $"\"{executablePath}\" --background", RegistryValueKind.String);
    }

    public void Disable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_keyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
