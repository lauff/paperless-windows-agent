namespace PaperlessAgent.Core.Configuration;

/// <summary>
/// Where the agent keeps its own state. Never inside a shared folder.
/// Default: <c>%LOCALAPPDATA%\PaperlessAgent</c>.
/// </summary>
public sealed class AgentPaths
{
    public AgentPaths(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = Path.GetFullPath(dataDirectory);
    }

    /// <summary>Environment variable that overrides the data directory (tests, portable use).</summary>
    public const string DataDirectoryVariable = "PAPERLESS_AGENT_DATA_DIR";

    public string DataDirectory { get; }

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public string TokenFile => Path.Combine(DataDirectory, "token.bin");

    /// <summary>The token before the last rotation, kept until the server's grace period ends.</summary>
    public string PreviousTokenFile => Path.Combine(DataDirectory, "token.prev.bin");

    public string IndexDatabase => Path.Combine(DataDirectory, "index.db");

    public string LogDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>Downloaded update packages and installer logs.</summary>
    public string UpdateDirectory => Path.Combine(DataDirectory, "updates");

    /// <summary>Default location, honoring <see cref="DataDirectoryVariable"/>.</summary>
    public static AgentPaths Default()
    {
        var overridden = Environment.GetEnvironmentVariable(DataDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return new AgentPaths(overridden);
        }

        var local = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        return new AgentPaths(Path.Combine(local, "PaperlessAgent"));
    }

    public void EnsureCreated() => Directory.CreateDirectory(DataDirectory);
}
