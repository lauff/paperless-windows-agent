using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaperlessAgent.Core.Configuration;

/// <summary>Outcome of loading the settings file.</summary>
public enum SettingsLoadStatus
{
    /// <summary>File read and valid.</summary>
    Loaded,

    /// <summary>No file yet; defaults returned (first start).</summary>
    Created,

    /// <summary>File read and migrated from an older schema.</summary>
    Migrated,

    /// <summary>File unreadable; defaults returned, the broken file was kept aside.</summary>
    Corrupt,
}

public sealed record SettingsLoadResult(AgentSettings Settings, SettingsLoadStatus Status, string? Error = null);

/// <summary>Reads and writes <c>settings.json</c> atomically, with schema migration.</summary>
public sealed class SettingsStore
{
    private readonly AgentPaths _paths;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    public SettingsStore(AgentPaths paths, TimeProvider? time = null)
    {
        _paths = paths;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Loads the settings. Never throws for a missing or corrupt file.</summary>
    public SettingsLoadResult Load()
    {
        lock (_gate)
        {
            var file = _paths.SettingsFile;
            if (!File.Exists(file))
            {
                var fresh = new AgentSettings();
                SaveCore(fresh);
                return new SettingsLoadResult(fresh, SettingsLoadStatus.Created);
            }

            try
            {
                var text = File.ReadAllText(file);
                var node = JsonNode.Parse(text) as JsonObject
                    ?? throw new JsonException("Settings root is not a JSON object.");
                var version = node["schema_version"]?.GetValue<int>() ?? 0;
                if (version > AgentSettings.CurrentSchemaVersion)
                {
                    throw new JsonException(
                        $"Settings schema {version} is newer than supported ({AgentSettings.CurrentSchemaVersion}).");
                }

                var migrated = version < AgentSettings.CurrentSchemaVersion;
                if (migrated)
                {
                    SettingsMigrations.Migrate(node, version);
                }

                var settings = node.Deserialize(AgentJsonContext.Default.AgentSettings)
                    ?? throw new JsonException("Settings are empty.");
                settings = Normalize(settings);
                if (migrated)
                {
                    SaveCore(settings);
                    return new SettingsLoadResult(settings, SettingsLoadStatus.Migrated);
                }

                return new SettingsLoadResult(settings, SettingsLoadStatus.Loaded);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException
                                           or IOException or UnauthorizedAccessException)
            {
                var backup = KeepAside(file);
                var fresh = new AgentSettings();
                return new SettingsLoadResult(
                    fresh,
                    SettingsLoadStatus.Corrupt,
                    $"Settings file could not be read ({ex.Message}). A copy was kept as '{backup}'.");
            }
        }
    }

    /// <summary>Writes the settings atomically (temp file + replace).</summary>
    public void Save(AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            SaveCore(Normalize(settings));
        }
    }

    private void SaveCore(AgentSettings settings)
    {
        _paths.EnsureCreated();
        var file = _paths.SettingsFile;
        var temp = file + ".tmp";
        var json = JsonSerializer.Serialize(settings, AgentJsonContext.Default.AgentSettings);
        File.WriteAllText(temp, json);
        File.Move(temp, file, overwrite: true);
    }

    private string? KeepAside(string file)
    {
        try
        {
            var stamp = _time.GetUtcNow().ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var backup = $"{file}.corrupt-{stamp}";
            File.Move(file, backup, overwrite: true);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static AgentSettings Normalize(AgentSettings settings)
    {
        var deviceId = string.IsNullOrWhiteSpace(settings.DeviceId) ? AgentSettings.NewDeviceId() : settings.DeviceId;
        return settings with
        {
            SchemaVersion = AgentSettings.CurrentSchemaVersion,
            DeviceId = deviceId,
            Shares = settings.Shares ?? [],
            FormerTrashFolders = settings.FormerTrashFolders ?? [],
        };
    }
}

/// <summary>Step-wise migrations of the raw settings JSON.</summary>
internal static class SettingsMigrations
{
    public static void Migrate(JsonObject node, int fromVersion)
    {
        for (var v = fromVersion; v < AgentSettings.CurrentSchemaVersion; v++)
        {
            switch (v)
            {
                case 0:
                    MigrateV0ToV1(node);
                    break;
                case 1:
                    MigrateV1ToV2(node);
                    break;
                default:
                    throw new JsonException($"No migration from settings schema {v}.");
            }
        }

        node["schema_version"] = AgentSettings.CurrentSchemaVersion;
    }

    /// <summary>
    /// Schema 0 (pre-release drafts): camelCase keys <c>serverUrl</c>, <c>deviceId</c>, <c>folders</c>
    /// (list of paths) and <c>uploadFolder</c>.
    /// </summary>
    private static void MigrateV0ToV1(JsonObject node)
    {
        Rename(node, "serverUrl", "server_url");
        Rename(node, "deviceId", "device_id");
        Rename(node, "uploadFolder", "upload_target");
        if (node["folders"] is JsonArray folders && node["shares"] is null)
        {
            var shares = new JsonArray();
            foreach (var folder in folders)
            {
                var path = folder?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var trimmed = path.TrimEnd('\\', '/');
                var name = trimmed.Split('\\', '/').LastOrDefault(s => s.Length > 0) ?? trimmed;
                shares.Add((JsonNode)new JsonObject
                {
                    ["share_id"] = ShareSettings.NewShareId(),
                    ["name"] = name,
                    ["path"] = path,
                });
            }

            node["shares"] = shares;
            node.Remove("folders");
        }
    }

    /// <summary>
    /// Schema 1 had one <c>upload_target</c> folder; schema 2 has <c>uploads_allowed</c> per share.
    /// The share that contains the old target (the deepest one) gets the flag.
    /// </summary>
    private static void MigrateV1ToV2(JsonObject node)
    {
        var target = node["upload_target"]?.GetValue<string>();
        node.Remove("upload_target");
        if (string.IsNullOrWhiteSpace(target) || node["shares"] is not JsonArray shares)
        {
            return;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        JsonObject? best = null;
        var bestLength = -1;
        foreach (var share in shares.OfType<JsonObject>())
        {
            var path = share["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if ((full.Equals(root, comparison) || full.StartsWith(root + Path.DirectorySeparatorChar, comparison)) && root.Length > bestLength)
            {
                best = share;
                bestLength = root.Length;
            }
        }

        if (best is not null)
        {
            best["uploads_allowed"] = true;
        }
    }

    private static void Rename(JsonObject node, string from, string to)
    {
        if (node[from] is { } value && node[to] is null)
        {
            node.Remove(from);
            node[to] = value;
        }
    }
}
