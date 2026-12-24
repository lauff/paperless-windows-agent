using System.Text;
using System.Text.Json.Nodes;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Live;

/// <summary>
/// The fork's windows_agent adapter (list, changes, download, stat, upload, move, delete, restore) against the real
/// agent engine (#33 part 2). The server side runs in <c>adapter_probe.py</c>, which uses the
/// adapter exactly like the sync and the download proxy; requests travel through the channel
/// layer and the agent's WebSocket connection.
/// </summary>
[Trait("Category", "Live")]
[Collection("Live server")]
public sealed class LiveAdapterTests
{
    private static readonly Dictionary<string, string> Files = new()
    {
        ["/a.pdf"] = "Invoice 2026-001",
        ["/Sub/b.pdf"] = "Letter",
    };

    [LiveAdapterFact]
    public async Task ListChangesDownloadAndStat()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync(Files);
        var device = await EnableAsync(server, agent, uploadsAllowed: false);

        // Full listing: every file, as created events, with a cursor for later changes.
        var listing = await ProbeAsync(agent, device, "changes", new JsonObject { ["cursor"] = null });
        Assert.True(listing["reset"]!.GetValue<bool>());
        var listed = Events(listing);
        Assert.Equal(["/Sub/b.pdf", "/a.pdf"], listed.Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.All(listed, e => Assert.Equal("created", e.Type));
        Assert.Equal(16, listed.Single(e => e.Path == "/a.pdf").Size);
        var cursor = listing["cursor"]!.GetValue<string>();
        Assert.Matches("^j:", cursor);

        // The user adds and deletes files; changes since the cursor report exactly that.
        agent.Write("/Inbox/new.pdf", "Contract");
        File.Delete(agent.Native("/Sub/b.pdf"));
        var changes = await WaitForChangesAsync(agent, device, cursor, e =>
            e.Any(x => x.Type == "created" && x.Path == "/Inbox/new.pdf")
            && e.Any(x => x.Type == "deleted" && x.Path == "/Sub/b.pdf"));
        Assert.False(changes["reset"]!.GetValue<bool>());
        Assert.NotEqual(cursor, changes["cursor"]!.GetValue<string>());

        // Download through the bridge (credit-based stream) returns the exact bytes.
        var fetched = await ProbeAsync(agent, device, "fetch", new JsonObject { ["path"] = "/a.pdf" });
        Assert.Equal("Invoice 2026-001", Encoding.UTF8.GetString(Convert.FromBase64String(fetched["content_b64"]!.GetValue<string>())));

        // A stable file id from the listing works as well as the path.
        var a = listed.Single(e => e.Path == "/a.pdf");
        var byId = await ProbeAsync(agent, device, "fetch", new JsonObject { ["path"] = "/a.pdf", ["external_id"] = a.ExternalId });
        Assert.Equal(fetched["sha256"]!.GetValue<string>(), byId["sha256"]!.GetValue<string>());

        Assert.True((await ProbeAsync(agent, device, "exists", new JsonObject { ["path"] = "/a.pdf" }))["exists"]!.GetValue<bool>());
        Assert.False((await ProbeAsync(agent, device, "exists", new JsonObject { ["path"] = "/Sub/b.pdf" }))["exists"]!.GetValue<bool>());

        // Missing files and paths outside the share are errors, never content.
        var missing = await ProbeAsync(agent, device, "fetch", new JsonObject { ["path"] = "/nope.pdf" }, expectError: true);
        Assert.NotNull(missing["error"]);
        var outside = await ProbeAsync(agent, device, "fetch", new JsonObject { ["path"] = "/../outside.txt" }, expectError: true);
        Assert.NotNull(outside["error"]);

        // Nothing in the share was changed by any of this.
        Assert.Equal("Invoice 2026-001", File.ReadAllText(agent.Native("/a.pdf")));
        Assert.Equal("Contract", File.ReadAllText(agent.Native("/Inbox/new.pdf")));
    }

    [LiveAdapterFact]
    public async Task UploadsOnlyWhereAllowedAndNeverReplaceAFile()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync(new Dictionary<string, string> { ["/Inbox/scan.pdf"] = "existing" });
        var device = await EnableAsync(server, agent, uploadsAllowed: false);
        var upload = new JsonObject
        {
            ["folder"] = "/Inbox",
            ["name"] = "scan.pdf",
            ["content_b64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("uploaded from Paperless")),
        };

        // The user did not allow uploads into this folder.
        Assert.False((await ProbeAsync(agent, device, "can_upload", []))["can_upload"]!.GetValue<bool>());
        var refused = await ProbeAsync(agent, device, "upload", (JsonObject)upload.DeepClone(), expectError: true);
        Assert.Equal("UploadNotSupported", refused["error"]!.GetValue<string>());
        Assert.Single(Directory.GetFiles(agent.Native("/Inbox")));

        // Allowed on the PC: a taken name is reported, and the server picks the next one. A server
        // without modes leaves that to the agent.
        await agent.Engine.SetModeAsync(agent.ShareId, ShareMode.UploadOnly);
        await WaitForAsync(async () => (await ProbeAsync(agent, device, "can_upload", []))["can_upload"]!.GetValue<bool>());
        var created = await ProbeAsync(agent, device, "upload", (JsonObject)upload.DeepClone(), expectError: true);
        if (created["error"] is { } error)
        {
            Assert.Equal("NameTaken", error.GetValue<string>());
            Assert.Single(Directory.GetFiles(agent.Native("/Inbox")));
            var numbered = (JsonObject)upload.DeepClone();
            numbered["name"] = "scan (PPL-1).pdf";
            created = await ProbeAsync(agent, device, "upload", numbered);
        }

        var path = created["item"]!["path"]!.GetValue<string>();

        Assert.Equal("/Inbox/scan (PPL-1).pdf", path);
        Assert.Equal("uploaded from Paperless", File.ReadAllText(agent.Native(path)));
        Assert.Equal("existing", File.ReadAllText(agent.Native("/Inbox/scan.pdf")));

        // Subfolders below the share may be created for an upload.
        upload["folder"] = "/Inbox/2026";
        var nested = await ProbeAsync(agent, device, "upload", upload);
        Assert.Equal("/Inbox/2026/scan.pdf", nested["item"]!["path"]!.GetValue<string>());
    }

    [LiveAdapterFact]
    public async Task MovesOnlyWhereAllowedAndNeverReplacesAFile()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync(new Dictionary<string, string>
        {
            ["/Inbox/scan.pdf"] = "Contract",
            ["/Inbox/copy.pdf"] = "Contract",
            ["/Archive/taken.pdf"] = "other",
        });
        var device = await EnableAsync(server, agent, uploadsAllowed: true);
        var listing = await ProbeAsync(agent, device, "changes", new JsonObject { ["cursor"] = null });
        var before = Events(listing).Single(e => e.Path == "/Inbox/scan.pdf");
        var cursor = listing["cursor"]!.GetValue<string>();

        await agent.Engine.SetModeAsync(agent.ShareId, ShareMode.MoveRename);
        if (!(await ProbeAsync(agent, device, "mode", []))["knows_modes"]!.GetValue<bool>())
        {
            // An older server keeps working with the new agent, but only uploads.
            Assert.True((await ProbeAsync(agent, device, "can_upload", []))["can_upload"]!.GetValue<bool>());
            return;
        }

        await WaitForAsync(async () => (await ProbeAsync(agent, device, "mode", []))["can_move"]!.GetValue<bool>());

        // Rename and move in one step; the file keeps its ID.
        var moved = await ProbeAsync(agent, device, "move", Move("/Inbox/scan.pdf", "/Contracts/2026", "Rental agreement.pdf"));
        Assert.Equal("/Contracts/2026/Rental agreement.pdf", moved["item"]!["path"]!.GetValue<string>());
        Assert.Equal(before.ExternalId, moved["item"]!["external_id"]!.GetValue<string>());
        Assert.Equal("Contract", File.ReadAllText(agent.Native("/Contracts/2026/Rental agreement.pdf")));
        Assert.False(File.Exists(agent.Native("/Inbox/scan.pdf")));
        await WaitForChangesAsync(agent, device, cursor, e =>
            e.Any(x => x.Type == "moved" && x.Path == "/Contracts/2026/Rental agreement.pdf" && x.ExternalId == before.ExternalId));

        var taken = await ProbeAsync(agent, device, "move", Move("/Inbox/copy.pdf", "/Archive", "taken.pdf"), expectError: true);
        Assert.Equal("NameTaken", taken["error"]!.GetValue<string>());
        Assert.Equal("other", File.ReadAllText(agent.Native("/Archive/taken.pdf")));

        await ProbeAsync(agent, device, "delete", new JsonObject { ["path"] = "/Inbox/copy.pdf" });
        Assert.False(File.Exists(agent.Native("/Inbox/copy.pdf")));
        var folder = await ProbeAsync(agent, device, "list_folder", new JsonObject { ["folder"] = "/Archive" });
        Assert.Equal(["/Archive/taken.pdf"], folder["paths"]!.AsArray().Select(p => p!.GetValue<string>()));

        // The user lowers the mode on the PC.
        await agent.Engine.SetModeAsync(agent.ShareId, ShareMode.UploadOnly);
        var refused = await ProbeAsync(agent, device, "move", Move("/Archive/taken.pdf", "/", "x.pdf"), expectError: true);
        Assert.Equal("OperationRefused", refused["error"]!.GetValue<string>());
        Assert.True(File.Exists(agent.Native("/Archive/taken.pdf")));
    }

    [LiveAdapterFact]
    public async Task DeletesAndRestoresFilesOfDocuments()
    {
        using var server = LiveServer.FromEnvironment();
        using var trash = new TempDirectory();
        await using var agent = await LiveAgent.StartAsync(new Dictionary<string, string>
        {
            ["/Bills/a.pdf"] = "Invoice",
            ["/Bills/b.pdf"] = "Letter",
        });
        var device = await EnableAsync(server, agent, uploadsAllowed: true);
        Assert.Equal(TrashFolderProblem.None, await agent.Engine.SetTrashFolderAsync(trash.Path));
        await agent.Engine.SetModeAsync(agent.ShareId, ShareMode.MoveRename);

        var mode = await ProbeAsync(agent, device, "mode", []);
        if (mode["removes_to"] is null)
        {
            // A server before lauff/paperless-ngx#194 never deletes files of documents.
            return;
        }

        await WaitForAsync(async () => (await ProbeAsync(agent, device, "mode", []))["can_move"]!.GetValue<bool>());
        var refused = await ProbeAsync(agent, device, "delete_document", new JsonObject { ["path"] = "/Bills/a.pdf" }, expectError: true);
        Assert.Equal("OperationRefused", refused["error"]!.GetValue<string>());
        Assert.True(File.Exists(agent.Native("/Bills/a.pdf")));

        await agent.Engine.SetModeAsync(agent.ShareId, ShareMode.MoveRenameDelete);
        await WaitForAsync(async () => (await ProbeAsync(agent, device, "mode", []))["can_delete"]!.GetValue<bool>());
        var place = (await ProbeAsync(agent, device, "mode", []))["removes_to"]!.GetValue<string>();
        Assert.Equal(OperatingSystem.IsWindows() ? "recycle_bin" : "trash_folder", place);

        // Where the file is, also if the answer had been lost.
        var deleted = await ProbeAsync(agent, device, "delete_document", new JsonObject { ["path"] = "/Bills/a.pdf" });
        Assert.False(File.Exists(agent.Native("/Bills/a.pdf")));
        Assert.Equal(place, deleted["removed"]!["place"]!.GetValue<string>());
        Assert.Equal(deleted["removed"]!.ToJsonString(), deleted["found"]!.ToJsonString());

        // Back again, but never over another file.
        var taken = await ProbeAsync(agent, device, "restore", Restore(deleted, "/Bills", "b.pdf"), expectError: true);
        Assert.Equal("NameTaken", taken["error"]!.GetValue<string>());
        Assert.Equal("Letter", File.ReadAllText(agent.Native("/Bills/b.pdf")));
        var restored = await ProbeAsync(agent, device, "restore", Restore(deleted, "/Bills/2026", "a.pdf"));
        Assert.Equal("/Bills/2026/a.pdf", restored["item"]!["path"]!.GetValue<string>());
        Assert.Equal("Invoice", File.ReadAllText(agent.Native("/Bills/2026/a.pdf")));

        // Emptying the trash in Paperless deletes files in the trash folder for good.
        deleted = await ProbeAsync(agent, device, "delete_document", new JsonObject { ["path"] = "/Bills/b.pdf" });
        await ProbeAsync(agent, device, "purge", new JsonObject { ["removed"] = deleted["removed"]!.DeepClone() });
        Assert.Empty(Directory.GetFiles(trash.Path, "*", SearchOption.AllDirectories));
        Assert.Equal("Invoice", File.ReadAllText(agent.Native("/Bills/2026/a.pdf")));
    }

    private static JsonObject Restore(JsonObject deleted, string folder, string name) =>
        new() { ["removed"] = deleted["removed"]!.DeepClone(), ["folder"] = folder, ["name"] = name };

    private static JsonObject Move(string path, string folder, string name) =>
        new() { ["path"] = path, ["folder"] = folder, ["name"] = name };

    private sealed record Event(string Type, string Path, string? ExternalId, long? Size);

    private static List<Event> Events(JsonObject answer) =>
        answer["events"]!.AsArray().Select(e => new Event(
            e!["type"]!.GetValue<string>(),
            e["path"]!.GetValue<string>(),
            e["external_id"]?.GetValue<string>(),
            e["size"]?.GetValue<long>())).ToList();

    /// <summary>Pairs, waits for the share on the server, sets the upload flag and enables the share.</summary>
    private static async Task<int> EnableAsync(LiveServer server, LiveAgent agent, bool uploadsAllowed)
    {
        await agent.Engine.SetModeAsync(agent.ShareId, uploadsAllowed ? ShareMode.UploadOnly : ShareMode.ReadOnly);
        var device = await agent.PairAsync(server);
        JsonObject? share = null;
        await WaitForAsync(async () => (share = await server.GetShareAsync(device, agent.ShareId)) is not null);
        await server.EnableShareAsync(share!["id"]!.GetValue<int>(), "pc" + device + agent.ShareId[2..8]);
        await EngineFixture.WaitUntilAsync(
            () => agent.Engine.GetStatus().Shares.Single(s => s.ShareId == agent.ShareId).ServerState == ShareState.Enabled,
            because: "share not enabled on the agent");
        await EngineFixture.WaitUntilAsync(() => agent.Engine.GetStatus().PendingHashes == 0, 60, "agent did not finish indexing");
        return device;
    }

    private static async Task<JsonObject> WaitForChangesAsync(LiveAgent agent, int device, string cursor, Func<List<Event>, bool> done)
    {
        JsonObject? answer = null;
        await WaitForAsync(async () =>
        {
            answer = await ProbeAsync(agent, device, "changes", new JsonObject { ["cursor"] = cursor });
            return done(Events(answer));
        });
        return answer!;
    }

    private static async Task<JsonObject> ProbeAsync(LiveAgent agent, int device, string action, JsonObject args, bool expectError = false)
    {
        args["device"] = device;
        args["share_id"] = agent.ShareId;
        args["action"] = action;
        var answer = await LiveServer.ProbeAsync(args);
        if (!expectError)
        {
            Assert.True(answer["error"] is null, $"{action}: {answer}");
        }

        return answer;
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "Condition not met in time.");
            await Task.Delay(500);
        }
    }
}
