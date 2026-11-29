using System.Security.Cryptography;
using System.Text.Json;

namespace NimboMount.Update;

public sealed record AppRelease(Version Version, string Tag, string SetupUrl, string Sha256, long Size);

public static class ReleaseFeed
{
    public const string LatestUrl = "https://api.github.com/repos/Coldsac/NimboMount/releases/latest";

    public const string SetupName = "NimboMount-Setup.exe";

    public static Version Normalize(Version version) =>
        new(version.Major, Math.Max(0, version.Minor), Math.Max(0, version.Build), Math.Max(0, version.Revision));

    public static string Format(Version version)
    {
        var normalized = Normalize(version);
        return normalized.Revision == 0
            ? normalized.Major + "." + normalized.Minor + "." + normalized.Build
            : normalized.ToString();
    }

    public static bool IsNewer(Version current, Version published) => Normalize(published) > Normalize(current);

    public static bool TryReadLatest(string json, out AppRelease? release)
    {
        release = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (Flag(root, "draft") || Flag(root, "prerelease"))
            {
                return false;
            }

            if (!root.TryGetProperty("tag_name", out var tagValue) || tagValue.GetString() is not { } tag)
            {
                return false;
            }

            if (!TryParseVersion(tag, out var version))
            {
                return false;
            }

            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = asset.TryGetProperty("name", out var nameValue) ? nameValue.GetString() : null;
                if (!string.Equals(name, SetupName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var url = asset.TryGetProperty("browser_download_url", out var urlValue) ? urlValue.GetString() : null;
                if (!IsSetupUrl(url))
                {
                    return false;
                }

                var digest = asset.TryGetProperty("digest", out var digestValue) ? digestValue.GetString() : null;
                if (!TryReadSha256(digest, out var hash))
                {
                    return false;
                }

                var size = asset.TryGetProperty("size", out var sizeValue) && sizeValue.TryGetInt64(out var bytes) ? bytes : 0;
                release = new AppRelease(version, tag, url!, hash, size);
                return true;
            }
        }

        return false;
    }

    public static bool TryParseVersion(string? tag, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var text = tag.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var plus = text.IndexOf('+');
        if (plus >= 0)
        {
            text = text[..plus];
        }

        if (!Version.TryParse(text, out var parsed) || parsed.Major < 0)
        {
            return false;
        }

        version = Normalize(parsed);
        return true;
    }

    public static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static bool HashEquals(string actual, string expected) =>
        actual.Trim().Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool IsSetupUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.IdnHost;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadSha256(string? digest, out string hash)
    {
        hash = "";
        if (string.IsNullOrWhiteSpace(digest))
        {
            return false;
        }

        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hex = digest[prefix.Length..].Trim();
        if (hex.Length != 64)
        {
            return false;
        }

        foreach (var character in hex)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        hash = hex;
        return true;
    }
}
