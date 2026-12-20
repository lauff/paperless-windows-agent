using System.Net.NetworkInformation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Diagnostics;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Security;
using PaperlessAgent.Core.Updates;
using PaperlessAgent.Host.Platform;

namespace PaperlessAgent.Host;

/// <summary>Builds the engine host. Used by the console entry point and the tray app.</summary>
public static class AgentHostBuilder
{
    public static HostApplicationBuilder Create(string[] args)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        var paths = AgentPaths.Default();
        builder.Logging.AddAgentFileLog(paths);
        builder.Services.AddAgentEngine(paths);
        return builder;
    }

    /// <summary>Adds the rolling log files in <see cref="AgentPaths.LogDirectory"/>.</summary>
    public static ILoggingBuilder AddAgentFileLog(this ILoggingBuilder logging, AgentPaths paths, RollingFileOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(logging);
        ArgumentNullException.ThrowIfNull(paths);
        logging.AddProvider(new RollingFileLoggerProvider(paths.LogDirectory, options));
        return logging;
    }

    /// <summary>Registers the engine and its hosted service.</summary>
    public static IServiceCollection AddAgentEngine(this IServiceCollection services, AgentPaths? paths = null)
    {
        services.AddSingleton(_ => paths ?? AgentPaths.Default());
        services.AddSingleton(sp => new AgentEngine(new AgentEngineOptions
        {
            Paths = sp.GetRequiredService<AgentPaths>(),
            TokenProtector = PlatformTokenProtector.Create(),
            LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
            Updates = CreateUpdateOptions(),
        }));
        services.AddSingleton<IAgentStatus>(sp => sp.GetRequiredService<AgentEngine>());
        services.AddSingleton<IAgentControl>(sp => sp.GetRequiredService<AgentEngine>());
        services.AddHostedService<AgentEngineService>();
        return services;
    }

    /// <summary>
    /// Auto-update from GitHub Releases, verified against the publisher that signed this
    /// executable. Windows only; off when <c>PAPERLESS_AGENT_NO_UPDATE=1</c>.
    /// </summary>
    private static UpdateOptions? CreateUpdateOptions()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("PAPERLESS_AGENT_NO_UPDATE") == "1"
            || Environment.ProcessPath is not { } executable)
        {
            return null;
        }

        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        return new UpdateOptions
        {
            Feed = new GitHubReleaseFeed(http),
            Verifier = AuthenticodeVerifier.ForExecutable(executable),
            Installer = new MsiUpdateInstaller(executable),
            Http = http,
        };
    }
}

/// <summary>Starts and stops the engine with the host; reconnects when the network comes back.</summary>
internal sealed class AgentEngineService(AgentEngine engine) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await engine.StartAsync(cancellationToken).ConfigureAwait(false);
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        await engine.StopAsync().ConfigureAwait(false);
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            engine.ReconnectNow();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => engine.ReconnectNow();
}
