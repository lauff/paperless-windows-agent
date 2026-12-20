using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Host;

namespace PaperlessAgent.Tray;

internal static class Program
{
    private const string InstanceName = @"Local\PaperlessAgent-Instance";
    internal const string ShowEventName = @"Local\PaperlessAgent-Show";

    [STAThread]
    private static int Main(string[] args)
    {
        var screenshots = Array.IndexOf(args, "--screenshots");
        if (screenshots >= 0)
        {
            ApplicationConfiguration.Initialize();
            return Screenshots.Run(args.ElementAtOrDefault(screenshots + 1) ?? "screenshots");
        }

        using var mutex = new Mutex(initiallyOwned: true, InstanceName, out var createdNew);
        if (!createdNew)
        {
            // Single instance: ask the running one to show its folder window, then exit.
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var show))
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
        host.StartAsync().GetAwaiter().GetResult();
        try
        {
            using var context = new TrayApplicationContext(
                host.Services.GetRequiredService<IAgentStatus>(),
                host.Services.GetRequiredService<IAgentControl>(),
                host.Services.GetRequiredService<AgentPaths>(),
                showWelcome: !background);
            Application.Run(context);
        }
        finally
        {
            host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        return 0;
    }
}
