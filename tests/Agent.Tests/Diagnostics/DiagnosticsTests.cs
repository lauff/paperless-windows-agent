using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PaperlessAgent.Core.Diagnostics;
using PaperlessAgent.Core.Pairing;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Diagnostics;

/// <summary>Diagnostics export and the guarantee that tokens never reach logs or the export.</summary>
public sealed class DiagnosticsTests
{
    private static Dictionary<string, string> ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        });
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    [Fact]
    public async Task ExportContainsLogsSettingsStatusAndNoSecrets()
    {
        ILoggerFactory? factory = null;
        await using var f = await EngineFixture.StartAsync(
            paired: false,
            beforeStart: fx => fx.Write("/Finance/invoice.pdf", "secret document content"),
            configureEngine: o =>
            {
                factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace)
                    .AddProvider(new RollingFileLoggerProvider(o.Paths.LogDirectory, new RollingFileOptions { MinimumLevel = LogLevel.Trace })));
                return o with { LoggerFactory = factory };
            });
        using var _ = factory;
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Shares[0].Files == 1);

        // Pair, connect, rotate: every step that handles a token.
        var code = f.Server.CreatePairingCode();
        Assert.True(PairingLink.TryNormalizeCode(code, out var normalized));
        Assert.True((await f.Engine.PairAsync(f.Server.BaseUrl, normalized)).Succeeded);
        var connection = await f.ConnectedAsync();
        var paired = f.Engine.GetTarget()!.Token;
        var rotated = f.Server.IssueToken();
        await connection.SendAndWaitReplyAsync(
            MessageType.RotateToken,
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["token"] = rotated, ["old_valid_until"] = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O") }),
            TestJson.Element);
        var download = await connection.DownloadAsync(f.ShareId, "/Finance/invoice.pdf");
        Assert.NotNull(download.End);

        var zipPath = Path.Combine(f.DataDirectory, "export", "diag.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        await f.Engine.ExportDiagnosticsAsync(zipPath);

        var entries = ReadZip(zipPath);
        Assert.Contains("environment.txt", entries.Keys);
        Assert.Contains("status.json", entries.Keys);
        Assert.Contains("settings.json", entries.Keys);
        Assert.Contains("logs/agent.log", entries.Keys);
        Assert.DoesNotContain(entries.Keys, k => k.Contains("token", StringComparison.OrdinalIgnoreCase) || k.EndsWith(".db", StringComparison.Ordinal));
        Assert.Contains("Connected", entries["logs/agent.log"], StringComparison.Ordinal);

        using var status = JsonDocument.Parse(entries["status.json"]);
        Assert.Equal("Connected", status.RootElement.GetProperty("connection").GetString());
        Assert.Equal(1, status.RootElement.GetProperty("shares")[0].GetProperty("files").GetInt32());
        Assert.True(status.RootElement.GetProperty("index").GetProperty("database_bytes").GetInt64() > 0);
        using var settings = JsonDocument.Parse(entries["settings.json"]);
        Assert.Equal(f.ShareRoot, settings.RootElement.GetProperty("shares")[0].GetProperty("path").GetString());

        var everything = string.Concat(entries.Values) + string.Concat(Directory.GetFiles(f.Paths.LogDirectory).Select(ReadShared));
        foreach (var secret in new[] { paired, rotated, code, normalized, f.Server.PairingRequests.Last().ToJsonString() })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("secret document content", everything, StringComparison.Ordinal);
        Assert.False(File.Exists(zipPath + ".tmp"));
    }

    [Fact]
    public void SettingsSecretsAreScrubbedAndMissingLogsAreFine()
    {
        using var dir = new TempDirectory();
        var paths = new Core.Configuration.AgentPaths(dir.Path);
        paths.EnsureCreated();
        File.WriteAllText(paths.SettingsFile, """{"server_url":"https://p.example","extra":{"api_token":"leak-1","nested":[{"password":"leak-2"}]}}""");
        var zipPath = dir.Combine("d.zip");
        var status = new Core.Engine.AgentStatusSnapshot(new Core.Connection.ConnectionStatus(Core.Connection.ConnectionState.Offline), false, false, 0, [], null, null, null, null);

        DiagnosticsExporter.Export(zipPath, paths, status, null);

        var entries = ReadZip(zipPath);
        Assert.DoesNotContain("leak-", entries["settings.json"], StringComparison.Ordinal);
        Assert.Contains("https://p.example", entries["settings.json"], StringComparison.Ordinal);
        Assert.DoesNotContain(entries.Keys, k => k.StartsWith("logs/", StringComparison.Ordinal));
    }

    [Fact]
    public void ExportOverwritesAnEarlierExportOfTheSameName()
    {
        using var dir = new TempDirectory();
        var paths = new Core.Configuration.AgentPaths(dir.Path);
        var zipPath = dir.Combine("d.zip");
        File.WriteAllText(zipPath, "old");
        var status = new Core.Engine.AgentStatusSnapshot(new Core.Connection.ConnectionStatus(Core.Connection.ConnectionState.Stopped), false, false, 0, [], null, null, null, null);

        DiagnosticsExporter.Export(zipPath, paths, status, null);

        Assert.Contains("settings.json", ReadZip(zipPath).Keys);
    }
}
