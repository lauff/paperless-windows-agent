using Microsoft.Extensions.Logging;

namespace PaperlessAgent.Tray;

/// <summary>Log messages of the tray process (ids 15xx).</summary>
internal static partial class TrayLog
{
    [LoggerMessage(1501, LogLevel.Information, "Agent {Version} started (process {ProcessId})")]
    public static partial void AgentStarted(ILogger logger, string version, int processId);

    [LoggerMessage(1502, LogLevel.Information, "Exit requested by the installer or updater")]
    public static partial void ExitRequested(ILogger logger);

    [LoggerMessage(1503, LogLevel.Information, "Tray closed; stopping")]
    public static partial void TrayClosed(ILogger logger);

    [LoggerMessage(1504, LogLevel.Information, "Stopped")]
    public static partial void AgentStopped(ILogger logger);

    [LoggerMessage(1505, LogLevel.Error, "Handling the exit request failed")]
    public static partial void ExitRequestFailed(ILogger logger, Exception exception);

    [LoggerMessage(1506, LogLevel.Warning, "Shutdown did not finish in time after an exit request; exiting now")]
    public static partial void ExitForced(ILogger logger);
}
