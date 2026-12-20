using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace PaperlessAgent.Core.Connection;

/// <summary>
/// Certificate validation. Normal validation always applies; a pinned custom CA (self-hosted
/// certificates) may only replace the trust anchor of an otherwise valid chain. There is no
/// "accept any certificate" mode.
/// </summary>
public static class TlsValidation
{
    /// <summary>Loads a custom CA from a PEM or DER file. Returns null for a null path.</summary>
    public static X509Certificate2? LoadCustomCa(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var text = File.ReadAllText(path);
        return text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromPem(text)
            : X509CertificateLoader.LoadCertificateFromFile(path);
    }

    public static bool Validate(X509Certificate? certificate, SslPolicyErrors errors, X509Certificate2? customCa)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        // Name mismatch or missing certificate is never acceptable.
        if (customCa is null || certificate is null || errors != SslPolicyErrors.RemoteCertificateChainErrors)
        {
            return false;
        }

        using var leaf = certificate as X509Certificate2 is { } c2 ? new X509Certificate2(c2) : new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(customCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        return chain.Build(leaf);
    }

    /// <summary>Plain <c>ws://</c>/<c>http://</c> is only allowed to the local machine (development).</summary>
    public static bool IsAllowedScheme(Uri uri) =>
        uri.Scheme is "wss" or "https"
        || (uri.Scheme is "ws" or "http" && uri.IsLoopback);
}
