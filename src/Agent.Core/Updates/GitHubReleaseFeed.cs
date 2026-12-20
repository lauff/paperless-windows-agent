using System.Net.Http.Headers;
using System.Text.Json;

namespace PaperlessAgent.Core.Updates;

/// <summary>
/// Reads <c>/repos/{owner}/{repo}/releases/latest</c> of the GitHub REST API (stable releases
/// only, drafts and pre-releases are excluded by GitHub). A release is installable when it has a
/// signed MSI named <c>PaperlessAgent-X.Y.Z-x64.msi</c> and <c>SHA256SUMS.txt</c>; unsigned
/// builds (<c>…-unsigned.msi</c>) are never offered.
/// </summary>
public sealed class GitHubReleaseFeed : IReleaseFeed
{
    public const string ChecksumsName = "SHA256SUMS.txt";
    private readonly HttpClient _http;
    private readonly Uri _latest;

    public GitHubReleaseFeed(HttpClient http, string repository = "lauff/paperless-windows-agent", Uri? apiBase = null)
    {
        _http = http;
        var root = apiBase ?? new Uri("https://api.github.com/");
        _latest = new Uri(root, $"repos/{repository}/releases/latest");
    }

    public static string MsiNameFor(AgentVersion version) => $"PaperlessAgent-{version.Core}-x64.msi";

    public async Task<ReleaseInfo?> GetLatestAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _latest);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("PaperlessAgent", AgentInfo.Version));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // no release yet
        }

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var bodyScope = body.ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Parse(json.RootElement);
    }

    /// <summary>Extracts the installable release from a GitHub release object, or null.</summary>
    public static ReleaseInfo? Parse(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object
            || Bool(release, "draft") || Bool(release, "prerelease")
            || !release.TryGetProperty("tag_name", out var tagElement) || tagElement.GetString() is not { } tag
            || !AgentVersion.TryParse(tag, out var version) || version.IsPreRelease
            || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var msiName = MsiNameFor(version);
        Uri? msi = null;
        Uri? sums = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (name is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            if (string.Equals(name, msiName, StringComparison.Ordinal))
            {
                msi = uri;
            }
            else if (string.Equals(name, ChecksumsName, StringComparison.Ordinal))
            {
                sums = uri;
            }
        }

        return msi is not null && sums is not null ? new ReleaseInfo(version, tag, msiName, msi, sums) : null;
    }

    /// <summary>Finds the SHA-256 for <paramref name="fileName"/> in a <c>sha256sum</c>-style file.</summary>
    public static string? FindChecksum(string checksums, string fileName)
    {
        foreach (var raw in checksums.Split('\n'))
        {
            var line = raw.Trim();
            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space != 64)
            {
                continue;
            }

            var name = line[space..].Trim().TrimStart('*');
            if (string.Equals(name, fileName, StringComparison.Ordinal))
            {
                var hash = line[..64].ToLowerInvariant();
                return hash.All(char.IsAsciiHexDigit) ? hash : null;
            }
        }

        return null;
    }

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
