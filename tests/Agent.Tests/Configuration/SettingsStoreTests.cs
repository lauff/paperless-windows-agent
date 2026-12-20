using System.Text.Json.Nodes;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Configuration;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly AgentPaths _paths;
    private readonly SettingsStore _store;

    public SettingsStoreTests()
    {
        _paths = new AgentPaths(_dir.Combine("data"));
        _store = new SettingsStore(_paths);
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void FirstLoadCreatesDefaultsWithDeviceId()
    {
        var result = _store.Load();

        Assert.Equal(SettingsLoadStatus.Created, result.Status);
        Assert.StartsWith("d-", result.Settings.DeviceId, StringComparison.Ordinal);
        Assert.True(File.Exists(_paths.SettingsFile));
        Assert.Empty(result.Settings.Shares);
        Assert.True(result.Settings.SkipCloudPlaceholders);
        Assert.True(result.Settings.Autostart);
        Assert.All(result.Settings.Shares, s => Assert.False(s.UploadsAllowed));
    }

    [Fact]
    public void DeviceIdIsStableAcrossLoads()
    {
        var first = _store.Load().Settings.DeviceId;
        var second = new SettingsStore(_paths).Load();

        Assert.Equal(SettingsLoadStatus.Loaded, second.Status);
        Assert.Equal(first, second.Settings.DeviceId);
    }

    [Fact]
    public void SaveAndLoadRoundTripsAllFields()
    {
        var settings = new AgentSettings
        {
            ServerUrl = new Uri("https://paperless.example.com/"),
            WebSocketUrl = new Uri("wss://paperless.example.com/ws/sources/agent/"),
            ServerDeviceNumber = 7,
            Shares =
            [
                new ShareSettings { ShareId = "s-1", Name = "Dokumente", Path = @"D:\Dokumente", UploadsAllowed = true },
                new ShareSettings { ShareId = "s-2", Name = "Ünïcödé", Path = @"\\nas\share\Ünïcödé" },
            ],
            Paused = true,
            Autostart = false,
            CustomCaFile = @"C:\certs\ca.pem",
            SkipCloudPlaceholders = false,
        };

        _store.Save(settings);
        var loaded = new SettingsStore(_paths).Load();

        Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
        Assert.Equal(settings.ServerUrl, loaded.Settings.ServerUrl);
        Assert.Equal(settings.WebSocketUrl, loaded.Settings.WebSocketUrl);
        Assert.Equal(7, loaded.Settings.ServerDeviceNumber);
        Assert.Equal(settings.Shares, loaded.Settings.Shares);
        Assert.True(loaded.Settings.Shares[0].UploadsAllowed);
        Assert.False(loaded.Settings.Shares[1].UploadsAllowed);
        Assert.True(loaded.Settings.Paused);
        Assert.False(loaded.Settings.Autostart);
        Assert.Equal(settings.CustomCaFile, loaded.Settings.CustomCaFile);
        Assert.False(loaded.Settings.SkipCloudPlaceholders);
    }

    [Fact]
    public void SaveIsAtomicAndLeavesNoTempFile()
    {
        _store.Save(new AgentSettings());
        Assert.False(File.Exists(_paths.SettingsFile + ".tmp"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("{\"schema_version\": \"one\"}")]
    [InlineData("{\"schema_version\": 1, \"shares\": 5}")]
    [InlineData("{\"schema_version\": 1, \"server_url\": 17}")]
    public void CorruptFileYieldsDefaultsAndClearErrorWithoutThrowing(string content)
    {
        _paths.EnsureCreated();
        File.WriteAllText(_paths.SettingsFile, content);

        var result = _store.Load();

        Assert.Equal(SettingsLoadStatus.Corrupt, result.Status);
        Assert.NotNull(result.Error);
        Assert.Contains("could not be read", result.Error, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(_paths.DataDirectory, "settings.json.corrupt-*"));
    }

    [Fact]
    public void NewerSchemaIsTreatedAsCorruptAndKeptAside()
    {
        _paths.EnsureCreated();
        File.WriteAllText(_paths.SettingsFile, "{\"schema_version\": 99}");

        var result = _store.Load();

        Assert.Equal(SettingsLoadStatus.Corrupt, result.Status);
        Assert.Contains("newer", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void MigratesSchema1UploadTargetToTheContainingShare()
    {
        _paths.EnsureCreated();
        var docs = Path.Combine(_paths.DataDirectory, "Docs");
        var archive = Path.Combine(_paths.DataDirectory, "Archive");
        var settings = new System.Text.Json.Nodes.JsonObject
        {
            ["schema_version"] = 1,
            ["device_id"] = "d-v1",
            ["upload_target"] = Path.Combine(docs, "Inbox"),
            ["shares"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["share_id"] = "s-docs", ["name"] = "Docs", ["path"] = docs },
                new System.Text.Json.Nodes.JsonObject { ["share_id"] = "s-arch", ["name"] = "Archive", ["path"] = archive }),
        };
        File.WriteAllText(_paths.SettingsFile, settings.ToJsonString());

        var result = _store.Load();

        Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
        Assert.True(result.Settings.Shares.Single(s => s.ShareId == "s-docs").UploadsAllowed);
        Assert.False(result.Settings.Shares.Single(s => s.ShareId == "s-arch").UploadsAllowed);
        var onDisk = JsonNode.Parse(File.ReadAllText(_paths.SettingsFile))!;
        Assert.Equal(2, onDisk["schema_version"]!.GetValue<int>());
        Assert.Null(onDisk["upload_target"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MigratesSchema1UploadTargetOutsideSharesOrNoneToNoUploads(bool outside)
    {
        _paths.EnsureCreated();
        var docs = Path.Combine(_paths.DataDirectory, "Docs");
        var settings = new System.Text.Json.Nodes.JsonObject
        {
            ["schema_version"] = 1,
            ["upload_target"] = outside ? Path.Combine(_paths.DataDirectory, "Elsewhere") : null,
            ["shares"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["share_id"] = "s-docs", ["name"] = "Docs", ["path"] = docs }),
        };
        File.WriteAllText(_paths.SettingsFile, settings.ToJsonString());

        var result = _store.Load();

        Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
        Assert.False(Assert.Single(result.Settings.Shares).UploadsAllowed);
    }

    [Fact]
    public void MigratesSchema0()
    {
        _paths.EnsureCreated();
        File.WriteAllText(_paths.SettingsFile, """
            {
              "serverUrl": "https://p.example.com/",
              "deviceId": "d-legacy",
              "folders": ["D:\\Docs\\", "E:\\Archiv", ""],
              "uploadFolder": "D:\\Inbox"
            }
            """);

        var result = _store.Load();

        Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
        Assert.Equal("d-legacy", result.Settings.DeviceId);
        Assert.Equal(new Uri("https://p.example.com/"), result.Settings.ServerUrl);
        Assert.Equal(2, result.Settings.Shares.Count);
        Assert.Equal("Docs", result.Settings.Shares[0].Name);
        Assert.Equal("Archiv", result.Settings.Shares[1].Name);
        Assert.All(result.Settings.Shares, s => Assert.StartsWith("s-", s.ShareId, StringComparison.Ordinal));

        var onDisk = JsonNode.Parse(File.ReadAllText(_paths.SettingsFile))!;
        Assert.Equal(AgentSettings.CurrentSchemaVersion, onDisk["schema_version"]!.GetValue<int>());
        Assert.Null(onDisk["folders"]);
    }

    [Fact]
    public void SettingsFileNeverContainsTokenField()
    {
        _store.Save(new AgentSettings { ServerUrl = new Uri("https://x.example/") });
        var text = File.ReadAllText(_paths.SettingsFile);
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://p.example.com/", "wss://p.example.com/ws/sources/agent/")]
    [InlineData("https://p.example.com", "wss://p.example.com/ws/sources/agent/")]
    [InlineData("https://p.example.com:8443/paperless/", "wss://p.example.com:8443/paperless/ws/sources/agent/")]
    [InlineData("http://localhost:8000/", "ws://localhost:8000/ws/sources/agent/")]
    public void DerivesWebSocketUrlFromServerUrl(string server, string expected)
    {
        var settings = new AgentSettings { ServerUrl = new Uri(server) };
        Assert.Equal(new Uri(expected), settings.ResolveWebSocketUrl());
    }

    [Fact]
    public void ExplicitWebSocketUrlWins()
    {
        var settings = new AgentSettings
        {
            ServerUrl = new Uri("https://p.example.com/"),
            WebSocketUrl = new Uri("wss://ws.example.com/custom/"),
        };
        Assert.Equal(new Uri("wss://ws.example.com/custom/"), settings.ResolveWebSocketUrl());
    }

    [Fact]
    public void NoServerMeansNoWebSocketUrl() => Assert.Null(new AgentSettings().ResolveWebSocketUrl());

    [Fact]
    public void DataDirectoryCanBeOverriddenByEnvironment()
    {
        var previous = Environment.GetEnvironmentVariable(AgentPaths.DataDirectoryVariable);
        try
        {
            Environment.SetEnvironmentVariable(AgentPaths.DataDirectoryVariable, _dir.Combine("override"));
            Assert.Equal(_dir.Combine("override"), AgentPaths.Default().DataDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AgentPaths.DataDirectoryVariable, previous);
        }
    }
}
