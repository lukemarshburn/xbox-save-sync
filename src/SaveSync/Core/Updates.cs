// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace SaveSync.Core;

/// <summary>A newer release on GitHub: its version, tag, the two asset URLs to download and the release page.</summary>
public sealed record UpdateRelease(Version Version, string Tag, string ExeUrl, string SumsUrl, string PageUrl);

/// <summary>
/// The parts of an update check that don't need a window: reading the release JSON, comparing versions, reading the
/// checksum file and hashing. The download and the swap live in the app; these rules stay testable without Windows.
/// </summary>
public static class Updates
{
    public const string LatestUrl = "https://api.github.com/repos/lukemarshburn/xbox-save-sync/releases/latest";
    public const string ExeAsset = "XboxSaveSync.exe";
    public const string SumsAsset = "SHA256SUMS.txt";

    /// <summary>A tag like "v1.2.0" as a Version. Anything but plain dotted numbers (a pre-release suffix, say) is ignored.</summary>
    public static bool TryVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        var t = tag?.Trim() ?? "";
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        if (t.Length == 0 || t.Any(c => !char.IsDigit(c) && c != '.')) return false;
        var parts = t.Split('.');
        if (parts.Length is < 2 or > 4 || parts.Any(p => p.Length == 0 || p.Length > 9)) return false;
        var n = parts.Select(p => int.Parse(p)).ToArray();
        version = new Version(n[0], n[1], n.Length > 2 ? n[2] : 0, n.Length > 3 ? n[3] : 0);
        return true;
    }

    /// <summary>"1.2.0" for a version, without a trailing zero build when it has none.</summary>
    public static string Display(Version v) => v.Revision > 0 ? v.ToString() : $"{v.Major}.{v.Minor}.{v.Build}";

    /// <summary>Only https, or plain http on this machine (for the build's fake release server).</summary>
    public static bool AllowedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        (u.Scheme == Uri.UriSchemeHttps ||
         (u.Scheme == Uri.UriSchemeHttp && (u.Host == "127.0.0.1" || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// The release when it is a real, published, strictly newer version with both assets; otherwise null.
    /// </summary>
    public static UpdateRelease? Parse(string json, Version current)
    {
        try
        {
            var doc = JsonDocument.Parse(json).RootElement;
            if (doc.ValueKind != JsonValueKind.Object) return null;
            if (doc.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
            if (doc.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
            var tag = doc.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (!TryVersion(tag, out var version) || version.CompareTo(current) <= 0) return null;
            if (!doc.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

            string? Url(string name) => assets.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.Object)
                .Where(a => a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == name)
                .Select(a => a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null)
                .FirstOrDefault(u => AllowedUrl(u));

            var exe = Url(ExeAsset);
            var sums = Url(SumsAsset);
            if (exe is null || sums is null) return null;
            var page = doc.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? "" : "";
            return new UpdateRelease(version, tag!.Trim(), exe, sums, page);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The lowercase hash listed for a file in a SHA256SUMS.txt ("&lt;hash&gt;  name" per line), or null.</summary>
    public static string? FindSum(string sums, string fileName)
    {
        foreach (var raw in sums.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length < 66) continue;
            var split = line.IndexOfAny(new[] { ' ', '\t' });
            if (split != 64) continue;
            var hash = line[..64];
            if (!hash.All(Uri.IsHexDigit)) continue;
            var name = line[(split + 1)..].TrimStart('*', ' ').Trim();
            if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase)) return hash.ToLowerInvariant();
        }
        return null;
    }

    public static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static bool Matches(string file, string expected)
    {
        try { return Sha256(file) == expected.ToLowerInvariant(); }
        catch (Exception) { return false; }
    }
}
