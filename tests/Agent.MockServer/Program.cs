using System.Text.Json;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.MockServer;

// Manual test server: `dotnet run --project tests/Agent.MockServer -- [port]`.
// Prints a pairing code, accepts the agent, enables every share, lists it and follows changes.
var port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : 8000;
await using var server = await MockPaperlessServer.StartAsync(port: port, quiet: false);
Console.WriteLine($"Mock paperless at {server.BaseUrl}");
Console.WriteLine($"Pairing: {server.BaseUrl}#pair={server.CreatePairingCode()}");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var cursors = new Dictionary<string, string?>();
while (!cts.IsCancellationRequested)
{
    MockAgentConnection connection;
    try
    {
        connection = await server.WaitForConnectionAsync(TimeSpan.FromDays(1)).WaitAsync(cts.Token);
    }
    catch (OperationCanceledException)
    {
        break;
    }

    Console.WriteLine($"Agent connected: {connection.Hello?.Hostname} {connection.Hello?.AgentVersion}, {connection.Hello?.Shares.Count} shares");
    foreach (var share in connection.Hello?.Shares ?? [])
    {
        cursors[share.ShareId] = await FullListAsync(connection, share.ShareId);
    }

    try
    {
        while (!connection.IsClosed && !cts.IsCancellationRequested)
        {
            var note = await connection.WaitForAsync(MessageType.ChangesAvailable, timeout: TimeSpan.FromDays(1)).WaitAsync(cts.Token);
            var shareId = note.Body.GetProperty("share_id").GetString()!;
            var result = await connection.ChangesAsync(shareId, cursors.GetValueOrDefault(shareId));
            var body = result.Body.Deserialize(ProtocolJsonContext.Default.ChangesResultBody)!;
            if (body.Reset)
            {
                cursors[shareId] = await FullListAsync(connection, shareId);
                continue;
            }

            foreach (var change in body.Changes)
            {
                Console.WriteLine($"  {shareId} {change.Kind,-8} {change.OldPath}{(change.OldPath is null ? string.Empty : " -> ")}{change.Item.Path} sha256={change.Item.Sha256?[..12]}");
            }

            cursors[shareId] = body.Cursor;
        }
    }
    catch (Exception ex) when (ex is OperationCanceledException or System.Threading.Channels.ChannelClosedException)
    {
    }

    Console.WriteLine("Agent disconnected");
}

static async Task<string?> FullListAsync(MockAgentConnection connection, string shareId)
{
    string? token = null;
    while (true)
    {
        var page = (await connection.ListAsync(shareId, token)).Body.Deserialize(ProtocolJsonContext.Default.ListResultBody)!;
        foreach (var item in page.Items)
        {
            Console.WriteLine($"  {shareId} {item.Path} ({item.Size} bytes)");
        }

        if (page.PageToken is null)
        {
            return page.Cursor;
        }

        token = page.PageToken;
    }
}
