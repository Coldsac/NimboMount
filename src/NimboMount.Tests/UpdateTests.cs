using NimboMount.Update;
using Xunit;

namespace NimboMount.Tests;

public class UpdateTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void LatestReleaseSelectsTheSetupAndItsChecksum()
    {
        var json = """
        {
          "tag_name": "v1.0.8",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "notes.zip",
              "browser_download_url": "https://github.com/Coldsac/NimboMount/archive/refs/tags/v1.0.8.zip",
              "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            {
              "name": "NimboMount-Setup.exe",
              "browser_download_url": "https://github.com/Coldsac/NimboMount/releases/download/v1.0.8/NimboMount-Setup.exe",
              "size": 42,
              "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            }
          ]
        }
        """;

        Assert.True(ReleaseFeed.TryReadLatest(json, out var release));
        Assert.NotNull(release);
        Assert.Equal(new Version(1, 0, 8, 0), release.Version);
        Assert.Equal("v1.0.8", release.Tag);
        Assert.Equal(42, release.Size);
        Assert.EndsWith("/NimboMount-Setup.exe", release.SetupUrl);
        Assert.True(ReleaseFeed.HashEquals(release.Sha256, Hash));
        Assert.True(ReleaseFeed.IsNewer(new Version(1, 0, 7), release.Version));
        Assert.False(ReleaseFeed.IsNewer(new Version(1, 0, 8, 0), release.Version));
        Assert.False(ReleaseFeed.IsNewer(new Version(1, 0, 9), release.Version));
    }

    [Fact]
    public void AReleaseWithoutAChecksumIsIgnored()
    {
        var missing = Release("v1.0.8", """{"name":"NimboMount-Setup.exe","browser_download_url":"https://github.com/Coldsac/NimboMount/releases/download/v1.0.8/NimboMount-Setup.exe"}""");
        Assert.False(ReleaseFeed.TryReadLatest(missing, out _));

        var preview = Release("v1.0.8", SetupAsset(), prerelease: true);
        Assert.False(ReleaseFeed.TryReadLatest(preview, out _));

        var plain = Release("v1.0.8", """{"name":"NimboMount-Setup.exe","browser_download_url":"http://example.com/NimboMount-Setup.exe","digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}""");
        Assert.False(ReleaseFeed.TryReadLatest(plain, out _));
    }

    [Fact]
    public void VersionTagsAndFileHashesRoundTrip()
    {
        Assert.True(ReleaseFeed.TryParseVersion("v1.0.8+abcdef", out var version));
        Assert.Equal(new Version(1, 0, 8, 0), version);
        Assert.Equal("1.0.8", ReleaseFeed.Format(version));
        Assert.False(ReleaseFeed.TryParseVersion("soon", out _));

        var path = Path.Combine(Path.GetTempPath(), "nimbomount-update-" + Guid.NewGuid().ToString("n"));
        try
        {
            File.WriteAllBytes(path, "nimbomount"u8.ToArray());
            var hash = ReleaseFeed.HashFile(path);
            Assert.Equal(64, hash.Length);
            Assert.True(ReleaseFeed.HashEquals(hash, hash.ToLowerInvariant()));
            Assert.False(ReleaseFeed.HashEquals(hash, Hash));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static string SetupAsset() =>
        """{"name":"NimboMount-Setup.exe","browser_download_url":"https://github.com/Coldsac/NimboMount/releases/download/v1.0.8/NimboMount-Setup.exe","digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}""";

    private static string Release(string tag, string asset, bool prerelease = false) =>
        "{\"tag_name\":\"" + tag + "\",\"draft\":false,\"prerelease\":" + (prerelease ? "true" : "false") + ",\"assets\":[" + asset + "]}";
}
