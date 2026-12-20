using Microsoft.Extensions.Hosting;
using PaperlessAgent.Host;

// Headless entry point (development, diagnostics). The tray app hosts the same engine in-process.
using var host = AgentHostBuilder.Create(args).Build();
await host.RunAsync().ConfigureAwait(false);
