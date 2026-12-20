using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using PaperlessAgent.Core.Updates;

namespace PaperlessAgent.Host.Platform;

/// <summary>
/// Installs a verified package silently and starts the agent again afterwards. A detached
/// PowerShell process in the user's session runs <c>msiexec</c>, waits for it and then starts the
/// installed agent in the background: the MSI itself asks the running agent to quit
/// (<c>PaperlessAgent.exe --exit</c>) but never starts it. If the installation fails, Windows
/// Installer rolls back and the old version is started again.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MsiUpdateInstaller(string agentExecutable) : IUpdateInstaller
{
    public static string MsiArguments(string packagePath, string logPath) =>
        $"/i \"{packagePath}\" /qn /norestart /l*v \"{logPath}\"";

    /// <summary>The PowerShell script run by the helper process.</summary>
    public static string Script(string msiexec, string packagePath, string logPath, string agentExecutable) =>
        $"Start-Process -FilePath {Quote(msiexec)} -ArgumentList {Quote(MsiArguments(packagePath, logPath))} -Wait -WindowStyle Hidden; "
        + $"Start-Process -FilePath {Quote(agentExecutable)} -ArgumentList '--background'";

    public void Install(string packagePath, string logPath)
    {
        var msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(Script(msiexec, packagePath, logPath, agentExecutable)));
        using var process = Process.Start(new ProcessStartInfo(powershell, $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("The update helper did not start.");
    }

    /// <summary>A PowerShell single-quoted string literal (no expansion; quotes doubled).</summary>
    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
