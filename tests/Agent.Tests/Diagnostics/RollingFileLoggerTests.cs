using Microsoft.Extensions.Logging;
using PaperlessAgent.Core.Diagnostics;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Diagnostics;

public sealed class RollingFileLoggerTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string Dir => _dir.Combine("logs");

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    [Fact]
    public void WritesFormattedLinesThatCanBeReadWhileOpen()
    {
        using var provider = new RollingFileLoggerProvider(Dir);
        var logger = provider.CreateLogger("PaperlessAgent.Core.Connection.AgentClient");

        logger.LogWarning(new EventId(1205, "x"), "Connection ended {Code}", 4401);
        logger.LogError(new InvalidOperationException("boom"), "Failed");

        var text = ReadShared(provider.CurrentFile);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z WRN AgentClient\[1205\]: Connection ended 4401\r?\n", text);
        Assert.Contains("ERR AgentClient: Failed", text, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException: boom", text, StringComparison.Ordinal);
    }

    [Fact]
    public void LevelsBelowTheMinimumAreSkipped()
    {
        using var provider = new RollingFileLoggerProvider(Dir, new RollingFileOptions { MinimumLevel = LogLevel.Warning });
        var logger = provider.CreateLogger("c");

        logger.LogInformation("info");
        logger.LogWarning("warn");

        Assert.False(logger.IsEnabled(LogLevel.Information));
        var text = ReadShared(provider.CurrentFile);
        Assert.DoesNotContain("info", text, StringComparison.Ordinal);
        Assert.Contains("warn", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FilesRollAndTotalSizeIsBounded()
    {
        var options = new RollingFileOptions { MaxFileBytes = 2000, MaxFiles = 3 };
        using var provider = new RollingFileLoggerProvider(Dir, options);
        var logger = provider.CreateLogger("c");

        var padding = new string('x', 50);
        for (var i = 0; i < 200; i++)
        {
            logger.LogInformation("line {Number} {Padding}", i, padding);
        }

        var files = Directory.GetFiles(Dir).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["agent.1.log", "agent.2.log", "agent.log"], files);
        Assert.All(Directory.GetFiles(Dir), f => Assert.True(new FileInfo(f).Length <= options.MaxFileBytes));
        Assert.Contains("line 199 ", ReadShared(provider.CurrentFile), StringComparison.Ordinal);
        Assert.DoesNotContain("line 0 ", string.Concat(Directory.GetFiles(Dir).Select(ReadShared)), StringComparison.Ordinal);
    }

    [Fact]
    public void LinesAreRedacted()
    {
        using var provider = new RollingFileLoggerProvider(Dir);
        const string Token = "super-secret-token";
        provider.CreateLogger("c").LogInformation("Authorization: Bearer {Token}", Token);

        Assert.DoesNotContain("super-secret-token", ReadShared(provider.CurrentFile), StringComparison.Ordinal);
    }

    [Fact]
    public void LoggingAfterDisposeIsIgnored()
    {
        var provider = new RollingFileLoggerProvider(Dir);
        var logger = provider.CreateLogger("c");
        provider.Dispose();

        logger.LogInformation("late");

        Assert.False(File.Exists(provider.CurrentFile));
    }
}
