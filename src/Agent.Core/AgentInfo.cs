using System.Reflection;

namespace PaperlessAgent.Core;

/// <summary>Static facts about the agent build.</summary>
public static class AgentInfo
{
    /// <summary>WebSocket subprotocol of protocol version 1.</summary>
    public const string Subprotocol = "paperless-agent.v1";

    /// <summary>Protocol major versions this agent speaks.</summary>
    public static IReadOnlyList<int> ProtocolVersions { get; } = [1];

    /// <summary>Agent version (informational version without build metadata).</summary>
    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var info = typeof(AgentInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = info.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? info[..plus] : info;
    }
}
