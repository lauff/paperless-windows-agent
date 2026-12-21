using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PaperlessAgent.Core;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Host;
using PaperlessAgent.Host.Platform;

namespace PaperlessAgent.Tray;

internal static class Program
{

    [STAThread]
    private static int Main(string[] args)
    {
        var screenshots = Array.IndexOf(args, "--screenshots");
        if (screenshots >= 0)
        {
            ApplicationConfiguration.Initialize();
            return Screenshots.Run(args.ElementAtOrDefault(screenshots + 1) ?? "screenshots");
        }

        if (args.Contains("--exit", StringComparer.OrdinalIgnoreCase))
        {
            // Installer and updater: stop a running instance so its files can be replaced.
            return InstanceSignals.RequestExit(TimeSpan.FromSeconds(20)) ? 0 : 1;
        }

        using var mutex = new Mutex(initiallyOwned: true, InstanceSignals.InstanceName, out var createdNew);
        if (!createdNew)
        {
            // Single instance: ask the running one to show its folder window, then exit.
            if (EventWaitHandle.TryOpenExisting(InstanceSignals.ShowEventName, out var show))
            {
                using (show)
                {
                    show.Set();
                }
            }

            return 0;
        }

        ApplicationConfiguration.Initialize();
        var background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);

        using var host = AgentHostBuilder.Create(args.Where(a => !a.StartsWith("--background", StringComparison.OrdinalIgnoreCase)).ToArray()).Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PaperlessAgent.Tray");
        TrayLog.AgentStarted(logger, AgentInfo.Version, Environment.ProcessId);
        host.StartAsync().GetAwaiter().GetResult();
        try
        {
            using var context = new TrayApplicationContext(
                host.Services.GetRequiredService<IAgentStatus>(),
                host.Services.GetRequiredService<IAgentControl>(),
                host.Services.GetRequiredService<AgentPaths>(),
                showWelcome: !background,
                logger);
            if (!context.ExitRequested)
            {
                // An exit request during startup can be handled before Run listens for it.
                Application.Run(context);
            }

            TrayLog.TrayClosed(logger);
        }
        finally
        {
            host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            TrayLog.AgentStopped(logger);
        }

        return 0;
    }
}
