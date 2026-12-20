using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PaperlessAgent.Host;

/// <summary>Builds the engine host. Used by the console entry point and the tray app.</summary>
public static class AgentHostBuilder
{
    public static HostApplicationBuilder Create(string[] args)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        builder.Services.AddAgentEngine();
        return builder;
    }

    /// <summary>Registers all engine services.</summary>
    public static IServiceCollection AddAgentEngine(this IServiceCollection services)
    {
        return services;
    }
}
