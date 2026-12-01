using System.Net;
using NimboMount.Mega;
using Xunit;

namespace NimboMount.Tests;

public class StreamTests
{
    [Fact]
    public void SequentialPlaybackPrefetchesAndASeekDoesNot()
    {
        var cursor = new MegaClient.StreamCursor();
        MegaClient.StreamCursor.Step step = default;
        long offset = 0;
        while (offset < MegaClient.StreamCursor.BlockBytes)
        {
            step = cursor.Note(offset, 64 * 1024);
            Assert.False(step.Jumped);
            Assert.False(step.Prefetch);
            offset += 64 * 1024;
        }

        step = cursor.Note(offset, 64 * 1024);
        Assert.False(step.Jumped);
        Assert.True(step.Prefetch);

        var jump = cursor.Note(9_000_000, 32 * 1024);
        Assert.True(jump.Jumped);
        Assert.False(jump.Prefetch);
    }

    [Fact]
    public async Task AShortReadFetchesOneBlock()
    {
        var plain = Pattern(MegaClient.StreamCursor.BlockBytes);
        var key = Key();
        var nonce = Nonce();
        var requests = 0;
        using var harness = Client(plain, key, nonce, onRequest: (_, _, _) =>
        {
            Interlocked.Increment(ref requests);
        });
        var buffer = new byte[32 * 1024];
        await harness.Client.ReadAsync("clip", 0, buffer, 0, buffer.Length, CancellationToken.None);
        await Task.Delay(50);
        Assert.Equal(1, requests);
        Assert.Equal(plain.AsSpan(0, buffer.Length).ToArray(), buffer);
    }

    [Fact]
    public async Task AForwardReadUsesSeveralConnections()
    {
        const int size = 10 * MegaClient.StreamCursor.BlockBytes;
        var plain = Pattern(size);
        var key = Key();
        var nonce = Nonce();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var current = 0;
        var max = 0;
        using var harness = Client(plain, key, nonce, onRequestAsync: async (_, _, cancellationToken) =>
        {
            var now = Interlocked.Increment(ref current);
            Interlocked.Increment(ref started);
            int seen;
            do
            {
                seen = Volatile.Read(ref max);
            }
            while (now > seen && Interlocked.CompareExchange(ref max, now, seen) != seen);

            await gate.Task.WaitAsync(cancellationToken);
            Interlocked.Decrement(ref current);
        });

        var buffer = new byte[MegaClient.StreamCursor.BlockBytes + (64 * 1024)];
        var reading = harness.Client.ReadAsync("clip", 0, buffer, 0, buffer.Length, CancellationToken.None);
        try
        {
            Assert.True(await Until(() => Volatile.Read(ref started) >= 4, 5000));
            Assert.True(Volatile.Read(ref max) >= 4);
        }
        finally
        {
            gate.TrySetResult();
            await reading;
        }

        Assert.Equal(plain.AsSpan(0, buffer.Length).ToArray(), buffer);
    }

    [Fact]
    public async Task AReadAcrossBlocksReturnsPlainBytes()
    {
        var plain = Pattern((2 * MegaClient.StreamCursor.BlockBytes) + 4096);
        var key = Key();
        var nonce = Nonce();
        using var harness = Client(plain, key, nonce);
        var buffer = new byte[plain.Length - 500];
        await harness.Client.ReadAsync("clip", 500, buffer, 0, buffer.Length, CancellationToken.None);
        Assert.Equal(plain.AsSpan(500, buffer.Length).ToArray(), buffer);
    }

    [Fact]
    public async Task PlaybackCacheDropsTheOldestBlocks()
    {
        var plain = Pattern(MegaClient.StreamCursor.BlockBytes);
        var key = Key();
        var nonce = Nonce();
        using var harness = Client(plain, key, nonce);
        harness.Client.DiskCacheCapBytes = 2 * MegaClient.StreamCursor.BlockBytes;
        harness.Client.DiskFreeReserveBytes = 0;
        var folder = Path.Combine(harness.Cache, "old");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < 5; i++)
        {
            var path = Path.Combine(folder, $"{i:x12}.bin");
            File.WriteAllBytes(path, new byte[MegaClient.StreamCursor.BlockBytes]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-5 + i));
        }

        var buffer = new byte[32 * 1024];
        await harness.Client.ReadAsync("clip", 0, buffer, 0, buffer.Length, CancellationToken.None);
        Assert.Equal(plain.AsSpan(0, buffer.Length).ToArray(), buffer);

        var bins = Directory.EnumerateFiles(harness.Cache, "*.bin", SearchOption.AllDirectories).ToArray();
        var total = bins.Sum(path => new FileInfo(path).Length);
        Assert.True(total <= harness.Client.DiskCacheCapBytes);
        Assert.Contains(bins, path => path.Contains($"{Path.DirectorySeparatorChar}clip{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));
    }

    private static Harness Client(
        byte[] plain,
        byte[] key,
        byte[] nonce,
        Action<long, int, CancellationToken>? onRequest = null,
        Func<long, int, CancellationToken, Task>? onRequestAsync = null)
    {
        var cache = Path.Combine(Path.GetTempPath(), "nimbomount-stream-" + Guid.NewGuid().ToString("N"));
        var handler = new RangeHandler(plain, key, nonce, onRequest, onRequestAsync);
        var client = new MegaClient(handler, cache);
        client.SeedTree(new byte[16], "user", "root");
        client.SeedReadable("clip", plain.LongLength, key, nonce, "http://files.test/blob");
        return new Harness(client, cache);
    }

    private sealed class Harness(MegaClient client, string cache) : IDisposable
    {
        public MegaClient Client { get; } = client;

        public string Cache { get; } = cache;

        public void Dispose()
        {
            Client.Dispose();
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(Cache))
                    {
                        Directory.Delete(Cache, recursive: true);
                    }

                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(40);
                }
            }
        }
    }

    private sealed class RangeHandler : HttpMessageHandler
    {
        private readonly byte[] _plain;
        private readonly byte[] _key;
        private readonly byte[] _nonce;
        private readonly Action<long, int, CancellationToken>? _onRequest;
        private readonly Func<long, int, CancellationToken, Task>? _onRequestAsync;

        public RangeHandler(
            byte[] plain,
            byte[] key,
            byte[] nonce,
            Action<long, int, CancellationToken>? onRequest,
            Func<long, int, CancellationToken, Task>? onRequestAsync)
        {
            _plain = plain;
            _key = key;
            _nonce = nonce;
            _onRequest = onRequest;
            _onRequestAsync = onRequestAsync;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var leaf = request.RequestUri!.Segments[^1];
            var parts = leaf.Split('-');
            var start = long.Parse(parts[0]);
            var end = long.Parse(parts[1]);
            var length = (int)(end - start + 1);
            if (_onRequestAsync != null)
            {
                await _onRequestAsync(start, length, cancellationToken);
            }
            else
            {
                _onRequest?.Invoke(start, length, cancellationToken);
            }

            var cipher = _plain.AsSpan((int)start, length).ToArray();
            MegaCrypto.CryptCtr(cipher, _key, _nonce, start);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(cipher),
            };
        }
    }

    private static async Task<bool> Until(Func<bool> ready, int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (ready())
            {
                return true;
            }

            await Task.Delay(10);
        }

        return ready();
    }

    private static byte[] Pattern(int length)
    {
        var plain = new byte[length];
        for (var i = 0; i < plain.Length; i++)
        {
            plain[i] = (byte)(i * 13 + 7);
        }

        return plain;
    }

    private static byte[] Key() => Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();

    private static byte[] Nonce() => Enumerable.Range(0, 8).Select(value => (byte)(value + 3)).ToArray();
}
