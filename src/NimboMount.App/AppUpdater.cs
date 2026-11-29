using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using NimboMount.Update;

namespace NimboMount;

public static class AppVersion
{
    public static Version Current { get; } = ReleaseFeed.Normalize(
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0));
}

public sealed class AppUpdater : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };

    public AppUpdater()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("NimboMount/" + ReleaseFeed.Format(AppVersion.Current));
    }

    public async Task<AppRelease?> CheckAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseFeed.LatestUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!ReleaseFeed.TryReadLatest(json, out var release) || release == null)
        {
            return null;
        }

        return ReleaseFeed.IsNewer(AppVersion.Current, release.Version) ? release : null;
    }

    public async Task<string> DownloadAsync(AppRelease release, string directory, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var finalPath = Path.Combine(directory, ReleaseFeed.SetupName);
        if (File.Exists(finalPath) && ReleaseFeed.HashEquals(ReleaseFeed.HashFile(finalPath), release.Sha256))
        {
            progress?.Report(1);
            return finalPath;
        }

        var partial = finalPath + ".partial";
        try
        {
            using var response = await _http.GetAsync(release.SetupUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? release.Size;
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long received = 0;
                var nextReport = Environment.TickCount64;
                while (true)
                {
                    var count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    received += count;
                    var now = Environment.TickCount64;
                    if (progress != null && total > 0 && now >= nextReport)
                    {
                        nextReport = now + 200;
                        progress.Report(Math.Clamp(received / (double)total, 0, 0.99));
                    }
                }
            }

            if (!ReleaseFeed.HashEquals(ReleaseFeed.HashFile(partial), release.Sha256))
            {
                throw new InvalidDataException("The downloaded setup did not match the published checksum.");
            }

            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }

            File.Move(partial, finalPath);
            progress?.Report(1);
            return finalPath;
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    public static void StartSetup(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public void Dispose() => _http.Dispose();

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
