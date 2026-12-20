using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;

namespace PaperlessAgent.Core.Diagnostics;

/// <summary>Index figures added to a diagnostics export.</summary>
public sealed record IndexStatistics(long DatabaseBytes, long JournalSequence, int FilesWithoutHashes);

/// <summary>
/// Builds the "export diagnostics" zip: log files, settings (secrets removed), status and index
/// statistics, environment. Never includes the token files, the index database or file contents.
/// </summary>
public static class DiagnosticsExporter
{
    private static readonly string[] SecretKeys = ["token", "pairing_code", "authorization", "password", "secret"];

    public static void Export(string zipPath, AgentPaths paths, AgentStatusSnapshot status, IndexStatistics? index, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(status);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var temp = zipPath + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                AddText(zip, "environment.txt", EnvironmentText(now));
                AddText(zip, "status.json", Status(status, index));
                AddText(zip, "settings.json", Settings(paths));
                if (Directory.Exists(paths.LogDirectory))
                {
                    foreach (var log in Directory.EnumerateFiles(paths.LogDirectory, "*.log").Order(StringComparer.Ordinal))
                    {
                        AddText(zip, "logs/" + Path.GetFileName(log), ReadShared(log));
                    }
                }
            }

            File.Move(temp, zipPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static void AddText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(LogRedactor.Redact(content)));
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string EnvironmentText(DateTimeOffset now) => string.Join(
        '\n',
        string.Create(CultureInfo.InvariantCulture, $"exported: {now:O}"),
        $"agent: {AgentInfo.Version}",
        $"protocol: {string.Join(',', AgentInfo.ProtocolVersions)}",
        $"os: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
        $".net: {RuntimeInformation.FrameworkDescription}",
        string.Empty);

    private static string Status(AgentStatusSnapshot status, IndexStatistics? index)
    {
        var shares = new JsonArray();
        foreach (var share in status.Shares)
        {
            shares.Add((JsonNode)new JsonObject
            {
                ["share_id"] = share.ShareId,
                ["name"] = share.Name,
                ["path"] = share.Path,
                ["server_state"] = share.ServerState,
                ["index_state"] = share.IndexState?.ToString(),
                ["files"] = share.Files,
                ["uploads_allowed"] = share.UploadsAllowed,
            });
        }

        var root = new JsonObject
        {
            ["connection"] = status.Connection.State.ToString(),
            ["connection_since"] = status.Connection.Since?.ToString("O", CultureInfo.InvariantCulture),
            ["last_error"] = status.Connection.LastError,
            ["paused"] = status.Paused,
            ["paired"] = status.Paired,
            ["server_url"] = status.ServerUrl?.ToString(),
            ["pending_hashes"] = status.PendingHashes,
            ["last_sync"] = status.LastSync?.ToString("O", CultureInfo.InvariantCulture),
            ["settings_error"] = status.SettingsError,
            ["shares"] = shares,
        };
        if (index is not null)
        {
            root["index"] = new JsonObject
            {
                ["database_bytes"] = index.DatabaseBytes,
                ["journal_sequence"] = index.JournalSequence,
                ["files_without_hashes"] = index.FilesWithoutHashes,
            };
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static string Settings(AgentPaths paths)
    {
        if (!File.Exists(paths.SettingsFile))
        {
            return "{}";
        }

        try
        {
            var node = JsonNode.Parse(ReadShared(paths.SettingsFile));
            Scrub(node);
            return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
        }
        catch (JsonException)
        {
            return "\"settings.json is not valid JSON\"";
        }
    }

    private static void Scrub(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (SecretKeys.Any(s => key.Contains(s, StringComparison.OrdinalIgnoreCase)))
                    {
                        obj[key] = LogRedactor.Mask;
                    }
                    else
                    {
                        Scrub(obj[key]);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Scrub(item);
                }

                break;
        }
    }
}
