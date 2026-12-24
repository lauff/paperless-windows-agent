using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.MockServer;

/// <summary>Behavior of the mock server; mutable while running.</summary>
public sealed class MockServerOptions
{
    /// <summary>Accepted device tokens.</summary>
    public ConcurrentDictionary<string, byte> ValidTokens { get; } = new(StringComparer.Ordinal);

    /// <summary>Pairing codes (8 chars, no dash, upper case) → device number.</summary>
    public ConcurrentDictionary<string, int> PairingCodes { get; } = new(StringComparer.Ordinal);

    /// <summary>Server-side state per share id; unknown shares get <see cref="DefaultShareState"/>.</summary>
    public ConcurrentDictionary<string, string> ShareStates { get; } = new(StringComparer.Ordinal);

    /// <summary>Mode per share id that the server has stored; unknown shares get none (old server).</summary>
    public ConcurrentDictionary<string, string> ShareModes { get; } = new(StringComparer.Ordinal);

    public string DefaultShareState { get; set; } = ShareState.Enabled;

    public ConcurrentDictionary<string, ShareHints> Hints { get; } = new(StringComparer.Ordinal);

    public int HeartbeatInterval { get; set; } = 30;

    public string ServerVersion { get; set; } = "3.6.2-fork.mock";

    /// <summary>If set, the server closes with this code right after <c>hello</c> (e.g. 4426).</summary>
    public int? CloseOnHello { get; set; }

    /// <summary>If true, the server does not answer <c>hello</c> (handshake timeout tests).</summary>
    public bool IgnoreHello { get; set; }

    /// <summary>Protocol version the server puts into <c>welcome</c>.</summary>
    public int WelcomeProtocol { get; set; } = 1;

    /// <summary>Wrong pairing attempts before the endpoint answers 429.</summary>
    public int PairingRateLimit { get; set; } = 5;

    /// <summary>
    /// <c>ws_url</c> announced in the pairing answer; null = the mock's own endpoint. Lets tests
    /// simulate a server behind a TLS-terminating proxy that announces an unencrypted URL.
    /// </summary>
    public Uri? AnnouncedWebSocketUrl { get; set; }

    /// <summary>TLS certificate; null = plain HTTP on loopback.</summary>
    public X509Certificate2? Certificate { get; set; }

    public static string NormalizeCode(string code) => code.Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
}
