using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NimboMount.Drive;

namespace NimboMount.Mega;

public sealed class MegaSession
{
    public required string Email { get; init; }

    public required string UserHandle { get; init; }

    public required string SessionId { get; init; }

    public required byte[] MasterKey { get; init; }
}

public sealed class MegaClient : ICloudStore, IDisposable
{
    private readonly HttpClient _http;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, RemoteNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _shareKeys = new(StringComparer.Ordinal);
    private int _sequence = Random.Shared.Next(1000, 9000);
    private string? _sid;
    private byte[]? _masterKey;
    private BigIntegerPair? _rsa;
    private string? _user;
    private string? _serverSequence;
    private bool _changeFeedStale;
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private readonly HashSet<string> _incomingShares = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteNode> _unplaced = new(StringComparer.Ordinal);
    private readonly string? _blockCacheRoot;
    private readonly SemaphoreSlim _downloadSlots = new(MegaCrypto.UploadConnections, MegaCrypto.UploadConnections);
    private readonly object _readGate = new();
    private readonly Dictionary<string, BlockFetch> _fetches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<CachedBlock>> _hotIndex = new(StringComparer.Ordinal);
    private readonly LinkedList<CachedBlock> _hotOrder = new();
    private readonly Dictionary<string, StreamCursor> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _epochs = new(StringComparer.Ordinal);
    private readonly LinkedList<DiskBlock> _diskOrder = new();
    private readonly Dictionary<string, LinkedListNode<DiskBlock>> _diskIndex = new(StringComparer.OrdinalIgnoreCase);
    private long _diskBytes;
    private bool _diskIndexed;
    private bool _loggedTrim;

    // Watched video stays on disk otherwise. 4 GB is enough for recent playback,
    // and the cache drive keeps 2 GB free.
    internal long DiskCacheCapBytes = 4L * 1024 * 1024 * 1024;
    internal long DiskFreeReserveBytes = 2L * 1024 * 1024 * 1024;

    public MegaClient(Action<string>? log = null)
        : this(log, CreateHandler(), blockCacheRoot: null)
    {
    }

    internal MegaClient(HttpMessageHandler handler, string blockCacheRoot)
        : this(null, handler, blockCacheRoot)
    {
    }

    private MegaClient(Action<string>? log, HttpMessageHandler handler, string? blockCacheRoot)
    {
        _log = log;
        _blockCacheRoot = blockCacheRoot;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(8) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("NimboMount/1.0");
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxConnectionsPerServer = MegaCrypto.UploadConnections + 4,
        EnableMultipleHttp2Connections = true,
        ConnectCallback = ConnectFast,
    };

    public string? Email { get; private set; }

    public string? UserHandle => _user;

    public string RootHandle { get; private set; } = "";

    public long TotalBytes { get; private set; }

    public long UsedBytes { get; private set; }

    public int SkippedItems { get; private set; }

    public bool IsConnected => _sid != null && _masterKey != null;

    public MegaSession ExportSession()
    {
        if (_sid == null || _masterKey == null || _user == null || Email == null)
        {
            throw new MegaException("Sign in before saving a session.");
        }

        return new MegaSession
        {
            Email = Email,
            UserHandle = _user,
            SessionId = _sid,
            MasterKey = _masterKey.ToArray(),
        };
    }

    public void Resume(MegaSession session)
    {
        Email = session.Email;
        _user = session.UserHandle;
        _sid = session.SessionId;
        _masterKey = session.MasterKey.ToArray();
        _rsa = null;
    }

    public async Task LoginAsync(string email, string password, string? mfa, CancellationToken cancellationToken)
    {
        email = email.Trim().ToLowerInvariant();
        var pre = await InvokeAsync(new JsonObject { ["a"] = "us0", ["user"] = email }, cancellationToken).ConfigureAwait(false);
        var version = pre.TryGetProperty("v", out var versionValue) ? versionValue.GetInt32() : 1;
        byte[] passwordKey;
        string userHash;
        if (version >= 2)
        {
            if (!pre.TryGetProperty("s", out var saltValue) || saltValue.GetString() is not { } saltText)
            {
                throw new MegaException("MEGA did not return an account salt.");
            }

            var derived = MegaCrypto.DerivePasswordKeyV2(password, MegaCodec.FromBase64(saltText));
            passwordKey = derived[..16];
            userHash = MegaCodec.ToBase64(derived.AsSpan(16, 16));
        }
        else
        {
            _log?.Invoke("Unlocking a legacy MEGA password. This can take a few seconds.");
            passwordKey = MegaCrypto.DerivePasswordKeyV1(password);
            userHash = MegaCrypto.UserHashV1(email, passwordKey);
        }

        var login = new JsonObject
        {
            ["a"] = "us",
            ["user"] = email,
            ["uh"] = userHash,
        };
        if (!string.IsNullOrWhiteSpace(mfa))
        {
            login["mfa"] = mfa.Trim();
        }

        var response = await InvokeAsync(login, cancellationToken).ConfigureAwait(false);
        var master = MegaCrypto.AesEcbCrypt(Align(MegaCodec.FromBase64(Required(response, "k"))), passwordKey, encrypt: false);
        if (master.Length < 16)
        {
            throw new MegaException("That password did not unlock this MEGA account.");
        }

        master = master[..16];
        var user = Required(response, "u");
        string sid;
        BigIntegerPair? rsa = null;
        if (response.TryGetProperty("tsid", out var temporary) && temporary.GetString() is { } temporarySid)
        {
            sid = temporarySid;
        }
        else
        {
            var privateBlob = MegaCrypto.AesEcbCrypt(Align(MegaCodec.FromBase64(Required(response, "privk"))), master, encrypt: false);
            var parts = MegaCrypto.ReadMpis(privateBlob, 4);
            if (parts.Count < 4
                || parts[1].GetBitLength() <= 1000
                || parts[0].GetBitLength() <= 1000
                || parts[2].GetBitLength() <= 2000)
            {
                throw new MegaException("That password did not unlock this MEGA account.");
            }

            var q = parts[0];
            var p = parts[1];
            var d = parts[2];
            var u = parts[3];
            if (MegaCrypto.ModInverse(q, p) != u)
            {
                throw new MegaException("That password did not unlock this MEGA account.");
            }

            var sessionPlain = MegaCrypto.RsaRawDecrypt(MegaCodec.FromBase64(Required(response, "csid")), d, p * q);
            if (sessionPlain.Length < 27)
            {
                throw new MegaException("That password did not unlock this MEGA account.");
            }

            var embeddedUser = Encoding.ASCII.GetString(sessionPlain, 16, 11);
            if (!string.Equals(embeddedUser, user, StringComparison.Ordinal))
            {
                throw new MegaException("That password did not unlock this MEGA account.");
            }

            sid = MegaCodec.ToBase64(sessionPlain.AsSpan(0, 43));
            rsa = new BigIntegerPair(d, p * q);
        }

        Email = email;
        _user = user;
        _sid = sid;
        _masterKey = master;
        _rsa = rsa;
    }

    public Task RefreshAsync(CancellationToken cancellationToken) =>
        RefreshAsync(cancellationToken, report: true);

    private async Task RefreshAsync(CancellationToken cancellationToken, bool report)
    {
        EnsureReady();
        var response = await InvokeAsync(new JsonObject { ["a"] = "f", ["c"] = 1 }, cancellationToken).ConfigureAwait(false);
        if (!response.TryGetProperty("f", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            throw new MegaException("MEGA did not return a file list.");
        }

        var raw = new List<RemoteNode>();
        foreach (var item in files.EnumerateArray())
        {
            var node = ReadRemote(item);
            if (node != null)
            {
                raw.Add(node);
            }
        }

        var sequence = ReadSequence(response);

        LoadShareKeys(response, raw);
        DecryptNodes(raw);
        var visible = BuildVisible(raw);
        lock (_gate)
        {
            _nodes.Clear();
            _hidden.Clear();
            _unplaced.Clear();
            MarkHidden(raw);
            foreach (var node in visible)
            {
                _nodes[node.Handle] = node;
            }

            RootHandle = raw.FirstOrDefault(node => node.Type == 2)?.Handle ?? "";
            SkippedItems = raw.Count(node => node.Type is 0 or 1 && !node.Unlocked);
            if (!string.IsNullOrEmpty(sequence))
            {
                _serverSequence = sequence;
            }
        }

        ClearMemoryCache();

        try
        {
            await RefreshQuotaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MegaException ex)
        {
            _log?.Invoke(ex.Message);
            if (TotalBytes <= UsedBytes)
            {
                TotalBytes = UsedBytes + (50L * 1024 * 1024 * 1024);
            }
        }

        if (!report)
        {
            return;
        }

        var filesCount = visible.Count(node => !node.IsDirectory);
        var folders = visible.Count(node => node.IsDirectory && node.Type == 1);
        _log?.Invoke($"Cloud Drive is ready. {folders:N0} folders, {filesCount:N0} files.");
        if (SkippedItems > 0)
        {
            _log?.Invoke($"{SkippedItems:N0} items were skipped because their keys could not be opened.");
        }
    }

    public async Task RefreshQuotaAsync(CancellationToken cancellationToken)
    {
        var quota = await InvokeAsync(new JsonObject { ["a"] = "uq", ["strg"] = 1, ["xfer"] = 1 }, cancellationToken).ConfigureAwait(false);
        if (quota.TryGetProperty("mstrg", out var total) && total.TryGetInt64(out var totalBytes))
        {
            TotalBytes = totalBytes;
        }

        if (quota.TryGetProperty("cstrg", out var used) && used.TryGetInt64(out var usedBytes))
        {
            UsedBytes = usedBytes;
        }
    }

    // sn is the cursor from the file list. The feed is a POST to /sc. A GET to /wsc is refused.
    // A full fetch of this account is the slow path, so a rejected cursor must not repeat it.
    public async Task<bool> WaitForChangesAsync(CancellationToken cancellationToken)
    {
        EnsureReady();
        var cursor = CurrentSequence();
        if (string.IsNullOrEmpty(cursor))
        {
            await RefreshAsync(cancellationToken, report: false).ConfigureAwait(false);
            if (string.IsNullOrEmpty(CurrentSequence()))
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }

            return false;
        }

        var body = await PostTextAsync(ChangeFeedUrl(cursor, _sid!), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            return false;
        }

        return await ConsumeEnvelopeAsync(ReadChangeEnvelope(body), followWait: true, cancellationToken).ConfigureAwait(false);
    }

    internal void SeedTree(byte[] masterKey, string userHandle, string rootHandle)
    {
        _masterKey = masterKey.ToArray();
        _user = userHandle;
        _sid = "sid";
        Email = "test@example.com";
        RootHandle = rootHandle;
        lock (_gate)
        {
            _nodes.Clear();
            _hidden.Clear();
            _unplaced.Clear();
            _shareKeys.Clear();
            _incomingShares.Clear();
            _nodes[rootHandle] = new RemoteNode
            {
                Handle = rootHandle,
                Type = 2,
                Name = "Cloud Drive",
                Unlocked = true,
            };
            _serverSequence = "seed";
        }
    }

    internal void SeedReadable(string handle, long size, byte[] aesKey, byte[] nonce, string downloadUrl)
    {
        lock (_gate)
        {
            _nodes[handle] = new RemoteNode
            {
                Handle = handle,
                ParentHandle = RootHandle,
                Type = 0,
                Size = size,
                Name = handle,
                Unlocked = true,
                AesKey = aesKey,
                Nonce = nonce,
                DownloadUrl = downloadUrl,
                DownloadExpires = DateTimeOffset.UtcNow.AddHours(1),
            };
        }
    }

    internal readonly record struct ChangeEnvelope(int Code, string? WaitUrl, string? Sequence, JsonElement Packets);

    internal static ChangeEnvelope ReadChangeEnvelope(string body)
    {
        JsonElement element;
        try
        {
            element = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(body) ? "null" : body);
        }
        catch (JsonException)
        {
            return new ChangeEnvelope(0, null, null, EmptyArray());
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var code))
        {
            return new ChangeEnvelope(code, null, null, EmptyArray());
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return new ChangeEnvelope(0, null, null, EmptyArray());
        }

        var wait = element.TryGetProperty("w", out var waitValue) && waitValue.ValueKind == JsonValueKind.String
            ? waitValue.GetString()
            : null;
        var sequence = ReadSequence(element);
        var packets = element.TryGetProperty("a", out var actions) && actions.ValueKind == JsonValueKind.Array
            ? actions.Clone()
            : EmptyArray();
        return new ChangeEnvelope(0, wait, sequence, packets);
    }

    internal bool ApplyAction(JsonElement packet)
    {
        if (packet.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var action = packet.TryGetProperty("a", out var name) ? name.GetString() : null;
        return action switch
        {
            "t" => ApplyTree(packet),
            "d" => ApplyDelete(packet),
            _ => false,
        };
    }

    public IReadOnlyList<CloudNode> Snapshot()
    {
        lock (_gate)
        {
            return _nodes.Values
                .Where(node => node.Type is 0 or 1)
                .Select(node => new CloudNode
                {
                    Handle = node.Handle,
                    ParentHandle = node.DisplayParent ?? node.ParentHandle ?? RootHandle ?? "",
                    Name = node.Name ?? node.Handle,
                    IsDirectory = node.IsDirectory,
                    Size = node.Size,
                    Modified = node.Modified,
                })
                .ToArray();
        }
    }

    public async Task ReadAsync(string handle, long offset, byte[] buffer, int bufferOffset, int count, CancellationToken cancellationToken)
    {
        RemoteNode node;
        lock (_gate)
        {
            if (!_nodes.TryGetValue(handle, out node!))
            {
                throw new MegaException("That file is no longer in the cloud drive.", -9);
            }
        }

        if (node.AesKey == null || node.Nonce == null)
        {
            throw new MegaException("This file has no readable key.");
        }

        if (count <= 0 || offset >= node.Size)
        {
            return;
        }

        count = (int)Math.Min(count, node.Size - offset);
        StreamCursor.Step step;
        lock (_readGate)
        {
            _cursors.TryGetValue(node.Handle, out var cursor);
            step = cursor.Note(offset, count);
            _cursors[node.Handle] = cursor;
        }

        // A seek, such as a player checking the end of a video, should not wait
        // behind blocks that were only being fetched for the previous position.
        if (step.Jumped)
        {
            CancelUnpinned(node.Handle);
        }

        var requested = new List<(long Start, int Length)>();
        var covered = offset;
        var end = offset + count;
        while (covered < end)
        {
            var start = covered / StreamCursor.BlockBytes * StreamCursor.BlockBytes;
            var length = BlockLength(node.Size, start);
            if (length <= 0)
            {
                break;
            }

            if (requested.Count == 0 || requested[^1].Start != start)
            {
                requested.Add((start, length));
            }

            covered = start + length;
        }

        if (requested.Count == 0)
        {
            return;
        }

        // Playback walks forward. The block being read and the next ones share
        // one download, on several connections. A single short probe does not
        // pull the rest of the file.
        var tasks = new Task<byte[]>[requested.Count];
        for (var i = 0; i < requested.Count; i++)
        {
            tasks[i] = ReadBlockAsync(node, requested[i].Start, requested[i].Length, pin: true, cancellationToken);
        }

        if (step.Prefetch)
        {
            var ahead = requested[^1].Start + StreamCursor.BlockBytes;
            for (var i = 0; i < StreamCursor.AheadBlocks && ahead < node.Size; i++)
            {
                var start = ahead;
                var length = BlockLength(node.Size, start);
                Forget(Task.Run(() => ReadBlockAsync(node, start, length, pin: false, CancellationToken.None)));
                ahead += StreamCursor.BlockBytes;
            }
        }

        var done = 0;
        for (var i = 0; i < tasks.Length && done < count; i++)
        {
            var plain = await tasks[i].ConfigureAwait(false);
            var position = offset + done;
            var inside = (int)(position - requested[i].Start);
            var copy = Math.Min(plain.Length - inside, count - done);
            if (copy <= 0)
            {
                break;
            }

            Buffer.BlockCopy(plain, inside, buffer, bufferOffset + done, copy);
            done += copy;
        }
    }

    public async Task<CloudNode> CreateFolderAsync(string parentHandle, string name, CancellationToken cancellationToken)
    {
        EnsureReady();
        var key = MegaCrypto.Random(16);
        var request = FolderPutRequest(
            parentHandle,
            MegaCodec.ToBase64(MegaCrypto.EncryptAttributes(name, key)),
            MegaCodec.ToBase64(MegaCrypto.AesEcbCrypt(key, _masterKey!, encrypt: true)));
        var response = await InvokeAsync(request, cancellationToken).ConfigureAwait(false);
        var created = ReadCreatedNode(response, parentHandle, name, isDirectory: true, size: 0);
        Remember(created, key, folder: true);
        return ToCloud(created);
    }

    public async Task<IUploadSession> BeginUploadAsync(long size, CancellationToken cancellationToken)
    {
        EnsureReady();
        if (size <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        var url = await RequestUploadUrlAsync(size, cancellationToken).ConfigureAwait(false);
        return new StreamingUpload(this, size, url, MegaCrypto.Random(16), MegaCrypto.Random(8));
    }

    public async Task<CloudNode> UploadAsync(
        string parentHandle,
        string name,
        string plainPath,
        string? replaceHandle,
        CancellationToken cancellationToken,
        Action<long>? onBytesSent = null)
    {
        EnsureReady();
        var length = new FileInfo(plainPath).Length;
        var aesKey = MegaCrypto.Random(16);
        var nonce = MegaCrypto.Random(8);
        if (length <= 0)
        {
            var handle = await PostEmptyAsync(cancellationToken).ConfigureAwait(false);
            var fileKey = MegaCrypto.PackFileKey(aesKey, nonce, MegaCrypto.ChunkMac(ReadOnlySpan<byte>.Empty, aesKey, nonce));
            onBytesSent?.Invoke(0);
            return await PublishFileAsync(parentHandle, name, replaceHandle, length, handle, aesKey, fileKey, cancellationToken).ConfigureAwait(false);
        }

        var url = await RequestUploadUrlAsync(length, cancellationToken).ConfigureAwait(false);
        var session = new StreamingUpload(this, length, url, aesKey, nonce);
        await session.SendAllAsync(plainPath, onBytesSent, cancellationToken).ConfigureAwait(false);
        return await session.CompleteAsync(parentHandle, name, replaceHandle, cancellationToken).ConfigureAwait(false);
    }

    public async Task RenameAsync(string handle, string name, CancellationToken cancellationToken)
    {
        RemoteNode node;
        lock (_gate)
        {
            if (!_nodes.TryGetValue(handle, out node!))
            {
                throw new MegaException("That item is no longer in the cloud drive.", -9);
            }
        }

        var attributeKey = node.IsDirectory ? node.RawKey : node.AesKey;
        if (attributeKey == null)
        {
            throw new MegaException("This item has no key, so it cannot be renamed.");
        }

        await InvokeAsync(new JsonObject
        {
            ["a"] = "a",
            ["n"] = handle,
            ["at"] = MegaCodec.ToBase64(MegaCrypto.EncryptAttributes(name, attributeKey)),
        }, cancellationToken).ConfigureAwait(false);
        node.Name = name;
    }

    public async Task MoveAsync(string handle, string newParent, CancellationToken cancellationToken)
    {
        await InvokeAsync(new JsonObject
        {
            ["a"] = "m",
            ["n"] = handle,
            ["t"] = newParent,
        }, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (_nodes.TryGetValue(handle, out var node))
            {
                node.ParentHandle = newParent;
                node.DisplayParent = newParent;
            }
        }
    }

    public async Task DeleteAsync(string handle, CancellationToken cancellationToken)
    {
        long size;
        lock (_gate)
        {
            size = _nodes.TryGetValue(handle, out var node) ? node.Size : 0;
        }

        await InvokeAsync(new JsonObject { ["a"] = "d", ["n"] = handle }, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            RemoveTree(handle);
        }

        UsedBytes = Math.Max(0, UsedBytes - size);
    }

    public void Dispose() => _http.Dispose();

    private async Task<CloudNode> PublishFileAsync(
        string parentHandle,
        string name,
        string? replaceHandle,
        long length,
        string completionHandle,
        byte[] aesKey,
        byte[] fileKey,
        CancellationToken cancellationToken)
    {
        long replaced = 0;
        if (!string.IsNullOrEmpty(replaceHandle))
        {
            lock (_gate)
            {
                if (_nodes.TryGetValue(replaceHandle, out var previous))
                {
                    replaced = previous.Size;
                }
            }
        }

        var node = new JsonObject
        {
            ["t"] = 0,
            ["h"] = completionHandle,
            ["a"] = MegaCodec.ToBase64(MegaCrypto.EncryptAttributes(name, aesKey)),
            ["k"] = MegaCodec.ToBase64(MegaCrypto.AesEcbCrypt(fileKey, _masterKey!, encrypt: true)),
        };
        if (!string.IsNullOrEmpty(replaceHandle))
        {
            node["ov"] = replaceHandle;
        }

        var response = await InvokeAsync(FilePutRequest(parentHandle, node), cancellationToken).ConfigureAwait(false);
        var created = ReadCreatedNode(response, parentHandle, name, isDirectory: false, length);
        Remember(created, fileKey, folder: false);
        if (!string.IsNullOrEmpty(replaceHandle) && replaceHandle != created.Handle)
        {
            lock (_gate)
            {
                _nodes.Remove(replaceHandle);
            }
        }

        DiscardCached(created.Handle);
        UsedBytes = Math.Max(0, UsedBytes - replaced + length);
        return ToCloud(created);
    }

    private async Task<string> RequestUploadUrlAsync(long length, CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(new JsonObject { ["a"] = "u", ["s"] = length, ["ssl"] = 2 }, cancellationToken).ConfigureAwait(false);
        var url = response.ValueKind == JsonValueKind.String
            ? response.GetString()
            : response.TryGetProperty("p", out var post) ? post.GetString() : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new MegaException("MEGA did not return an upload address.");
        }

        return url;
    }

    private async Task<string> PostEmptyAsync(CancellationToken cancellationToken)
    {
        var url = await RequestUploadUrlAsync(0, cancellationToken).ConfigureAwait(false);
        using var content = new ByteArrayContent([]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var request = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/0") { Content = content };
        request.Headers.ExpectContinue = false;
        using var posted = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = (await posted.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
        return ReadCompletion(body, posted.IsSuccessStatusCode, finalChunk: true)
            ?? throw new MegaException("MEGA did not accept the upload.");
    }

    private async Task<string?> PostChunkAsync(string url, long offset, byte[] cipher, CancellationToken cancellationToken)
    {
        using var content = new ByteArrayContent(cipher);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            url.TrimEnd('/') + "/" + offset.ToString(CultureInfo.InvariantCulture))
        {
            Content = content,
        };
        request.Headers.ExpectContinue = false;
        using var posted = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = (await posted.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
        return ReadCompletion(body, posted.IsSuccessStatusCode, finalChunk: false);
    }

    private static async ValueTask<Stream> ConnectFast(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
        {
            DualMode = true,
            NoDelay = true,
        };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string? ReadCompletion(string body, bool httpOk, bool finalChunk)
    {
        if (!httpOk || body.StartsWith('-') || body.StartsWith('<'))
        {
            throw new MegaException("MEGA did not accept the upload.");
        }

        if (body.Length == 0)
        {
            if (finalChunk)
            {
                throw new MegaException("MEGA did not accept the upload.");
            }

            return null;
        }

        if (body.StartsWith('"'))
        {
            return JsonSerializer.Deserialize<string>(body) ?? throw new MegaException("MEGA did not accept the upload.");
        }

        return body;
    }

    private async Task<byte[]> ReadBlockAsync(
        RemoteNode node,
        long start,
        int length,
        bool pin,
        CancellationToken cancellationToken)
    {
        try
        {
            return await BlockAsync(node, start, length, pin, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pin && !cancellationToken.IsCancellationRequested)
        {
            return await BlockAsync(node, start, length, pin, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<byte[]> BlockAsync(RemoteNode node, long start, int length, bool pin, CancellationToken cancellationToken)
    {
        var key = BlockKey(node.Handle, start);
        if (TryHot(key, out var hot))
        {
            return Task.FromResult(hot);
        }

        var disk = ReadDisk(node.Handle, start, length);
        if (disk != null)
        {
            StoreHot(key, disk);
            return Task.FromResult(disk);
        }

        lock (_readGate)
        {
            if (_fetches.TryGetValue(key, out var existing))
            {
                if (pin)
                {
                    existing.Pins++;
                }

                return existing.Work;
            }

            var created = new BlockFetch { Pins = pin ? 1 : 0 };
            created.Work = Task.Run(() => DownloadCore(node, start, length, key, created));
            _fetches[key] = created;
            return created.Work;
        }
    }

    private async Task<byte[]> DownloadCore(RemoteNode node, long start, int length, string key, BlockFetch fetch)
    {
        var epoch = Epoch(node.Handle);
        var acquired = false;
        try
        {
            await _downloadSlots.WaitAsync(fetch.Cancel.Token).ConfigureAwait(false);
            acquired = true;
            var cached = ReadDisk(node.Handle, start, length);
            if (cached != null)
            {
                StoreHot(key, cached);
                return cached;
            }

            var cipher = await DownloadCipher(node, start, length, fetch.Cancel.Token).ConfigureAwait(false);
            if (node.AesKey == null || node.Nonce == null)
            {
                throw new MegaException("This file has no readable key.");
            }

            MegaCrypto.CryptCtr(cipher, node.AesKey, node.Nonce, start);
            if (Epoch(node.Handle) == epoch)
            {
                StoreHot(key, cipher);
                try
                {
                    await WriteDiskAsync(node.Handle, start, cipher).ConfigureAwait(false);
                    if (Epoch(node.Handle) != epoch)
                    {
                        var stale = Path.GetFullPath(Path.Combine(BlockFolder(node.Handle), $"{start:x12}.bin"));
                        ForgetDisk(stale);
                        TryDelete(stale);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            return cipher;
        }
        finally
        {
            if (acquired)
            {
                _downloadSlots.Release();
            }

            lock (_readGate)
            {
                if (_fetches.TryGetValue(key, out var current) && ReferenceEquals(current, fetch))
                {
                    _fetches.Remove(key);
                }
            }
        }
    }

    private async Task<byte[]> DownloadCipher(RemoteNode node, long start, int length, CancellationToken cancellationToken)
    {
        var url = await DownloadUrlAsync(node, cancellationToken).ConfigureAwait(false);
        var cipher = await ReadRange(url, start, length, cancellationToken).ConfigureAwait(false);
        if (cipher != null)
        {
            return cipher;
        }

        await node.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (node.DownloadUrl == url)
            {
                node.DownloadUrl = null;
            }
        }
        finally
        {
            node.Gate.Release();
        }

        url = await DownloadUrlAsync(node, cancellationToken).ConfigureAwait(false);
        return await ReadRange(url, start, length, cancellationToken).ConfigureAwait(false)
            ?? throw new MegaException("MEGA returned a short read.");
    }

    private async Task<byte[]?> ReadRange(string url, long start, int length, CancellationToken cancellationToken)
    {
        var end = start + length - 1;
        using var response = await _http.GetAsync($"{url}/{start}-{end}", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var cipher = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (cipher.Length < length)
        {
            throw new MegaException("MEGA returned a short read.");
        }

        return cipher.Length == length ? cipher : cipher[..length];
    }

    private async Task<string> DownloadUrlAsync(RemoteNode node, CancellationToken cancellationToken)
    {
        await node.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (node.DownloadUrl != null && DateTimeOffset.UtcNow < node.DownloadExpires)
            {
                return node.DownloadUrl;
            }

            var response = await InvokeAsync(new JsonObject
            {
                ["a"] = "g",
                ["g"] = 1,
                ["ssl"] = 2,
                ["n"] = node.Handle,
            }, cancellationToken).ConfigureAwait(false);
            var url = response.TryGetProperty("g", out var value) ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new MegaException("MEGA did not return a download address.");
            }

            node.DownloadUrl = url;
            node.DownloadExpires = DateTimeOffset.UtcNow.AddMinutes(4);
            return url;
        }
        finally
        {
            node.Gate.Release();
        }
    }

    private static int BlockLength(long size, long start)
    {
        var remain = size - start;
        if (remain <= 0)
        {
            return 0;
        }

        return (int)Math.Min(StreamCursor.BlockBytes, remain);
    }

    private static string BlockKey(string handle, long start) => handle + ":" + start.ToString("x12");

    private string BlockFolder(string handle) => Path.Combine(BlockCacheRoot, handle);

    private string BlockCacheRoot => _blockCacheRoot ?? CacheRoot;

    private bool TryHot(string key, out byte[] data)
    {
        lock (_readGate)
        {
            if (_hotIndex.TryGetValue(key, out var node))
            {
                _hotOrder.Remove(node);
                _hotOrder.AddFirst(node);
                data = node.Value.Data;
                return true;
            }
        }

        data = [];
        return false;
    }

    private void StoreHot(string key, byte[] data)
    {
        lock (_readGate)
        {
            if (_hotIndex.TryGetValue(key, out var existing))
            {
                _hotOrder.Remove(existing);
                _hotOrder.AddFirst(existing);
                return;
            }

            var node = _hotOrder.AddFirst(new CachedBlock(key, data));
            _hotIndex[key] = node;
            while (_hotOrder.Count > 32)
            {
                var last = _hotOrder.Last!;
                _hotOrder.RemoveLast();
                _hotIndex.Remove(last.Value.Key);
            }
        }
    }

    private byte[]? ReadDisk(string handle, long start, int length)
    {
        var path = Path.GetFullPath(Path.Combine(BlockFolder(handle), $"{start:x12}.bin"));
        EnsureDiskIndex();
        TouchDisk(path);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var cached = File.ReadAllBytes(path);
            if (cached.Length != length)
            {
                return null;
            }

            TouchDisk(path);
            return cached;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task WriteDiskAsync(string handle, long start, byte[] plain)
    {
        EnsureDiskIndex();
        TrimDiskCache();
        var folder = BlockFolder(handle);
        var finalPath = Path.GetFullPath(Path.Combine(folder, $"{start:x12}.bin"));
        var partPath = finalPath + ".part";
        if (!await TryWriteBlockAsync(folder, partPath, finalPath, plain).ConfigureAwait(false))
        {
            TrimDiskCache();
            if (!await TryWriteBlockAsync(folder, partPath, finalPath, plain).ConfigureAwait(false))
            {
                TryDelete(partPath);
                return;
            }
        }

        RememberDisk(finalPath, plain.LongLength);
        TrimDiskCache();
    }

    private async Task<bool> TryWriteBlockAsync(string folder, string partPath, string finalPath, byte[] plain)
    {
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(partPath, plain).ConfigureAwait(false);
            File.Move(partPath, finalPath, overwrite: true);
            return true;
        }
        catch (IOException)
        {
            TryDelete(partPath);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            TryDelete(partPath);
            return false;
        }
    }

    private void EnsureDiskIndex()
    {
        lock (_readGate)
        {
            if (_diskIndexed)
            {
                return;
            }
        }

        var found = new List<(string Path, long Length, DateTime Written)>();
        var root = BlockCacheRoot;
        if (Directory.Exists(root))
        {
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(path);
                    continue;
                }

                if (!path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    found.Add((Path.GetFullPath(path), info.Length, info.LastWriteTimeUtc));
                }
                catch (IOException)
                {
                }
            }
        }

        found.Sort((left, right) => left.Written.CompareTo(right.Written));
        lock (_readGate)
        {
            if (_diskIndexed)
            {
                return;
            }

            foreach (var item in found)
            {
                AddDiskLocked(item.Path, item.Length);
            }

            _diskIndexed = true;
        }

        TrimDiskCache();
    }

    private void RememberDisk(string path, long length)
    {
        lock (_readGate)
        {
            if (_diskIndex.TryGetValue(path, out var existing))
            {
                _diskBytes -= existing.Value.Length;
                existing.Value.Length = length;
                _diskBytes += length;
                _diskOrder.Remove(existing);
                _diskOrder.AddLast(existing);
                return;
            }

            AddDiskLocked(path, length);
        }
    }

    private void AddDiskLocked(string path, long length)
    {
        var node = _diskOrder.AddLast(new DiskBlock(path, length));
        _diskIndex[path] = node;
        _diskBytes += length;
    }

    private void TouchDisk(string path)
    {
        lock (_readGate)
        {
            if (!_diskIndex.TryGetValue(path, out var node))
            {
                return;
            }

            _diskOrder.Remove(node);
            _diskOrder.AddLast(node);
        }
    }

    private void ForgetDisk(string path)
    {
        lock (_readGate)
        {
            RemoveDiskLocked(path);
        }
    }

    private void ForgetDiskUnder(string folder)
    {
        var prefix = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        lock (_readGate)
        {
            foreach (var path in _diskIndex.Keys.Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                RemoveDiskLocked(path);
            }
        }
    }

    private void RemoveDiskLocked(string path)
    {
        if (!_diskIndex.Remove(path, out var node))
        {
            return;
        }

        _diskBytes -= node.Value.Length;
        _diskOrder.Remove(node);
        if (_diskBytes < 0)
        {
            _diskBytes = 0;
        }
    }

    private void TrimDiskCache()
    {
        EnsureDiskIndex();
        List<string> doomed;
        lock (_readGate)
        {
            var excess = _diskBytes - DiskCacheCapBytes;
            var freeShort = DiskFreeReserveBytes - FreeBytes();
            var need = Math.Max(excess, freeShort);
            doomed = [];
            while (need > 0 && _diskOrder.First != null)
            {
                var node = _diskOrder.First;
                var length = node.Value.Length;
                RemoveDiskLocked(node.Value.Path);
                doomed.Add(node.Value.Path);
                need -= length;
            }
        }

        if (doomed.Count == 0)
        {
            return;
        }

        foreach (var path in doomed)
        {
            TryDelete(path);
            RemoveEmptyCacheFolders(path);
        }

        if (!_loggedTrim)
        {
            _loggedTrim = true;
            _log?.Invoke("Removed old playback cache to leave free disk space.");
        }
    }

    private long FreeBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(BlockCacheRoot));
            if (string.IsNullOrEmpty(root))
            {
                return long.MaxValue;
            }

            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (IOException)
        {
            return long.MaxValue;
        }
        catch (UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    private void RemoveEmptyCacheFolders(string path)
    {
        var root = Path.GetFullPath(BlockCacheRoot).TrimEnd(Path.DirectorySeparatorChar);
        var dir = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(dir)
            && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    return;
                }

                Directory.Delete(dir);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            dir = Path.GetDirectoryName(dir);
        }
    }

    private int Epoch(string handle)
    {
        lock (_readGate)
        {
            return _epochs.TryGetValue(handle, out var epoch) ? epoch : 0;
        }
    }

    private void CancelUnpinned(string handle)
    {
        CancellationTokenSource[] tokens;
        var prefix = handle + ":";
        lock (_readGate)
        {
            tokens = _fetches
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal) && pair.Value.Pins == 0)
                .Select(pair => pair.Value.Cancel)
                .ToArray();
        }

        foreach (var token in tokens)
        {
            try
            {
                token.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void DiscardCached(string handle)
    {
        lock (_readGate)
        {
            _epochs[handle] = (_epochs.TryGetValue(handle, out var epoch) ? epoch : 0) + 1;
            _cursors.Remove(handle);
            var prefix = handle + ":";
            foreach (var key in _hotIndex.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                if (_hotIndex.Remove(key, out var node))
                {
                    _hotOrder.Remove(node);
                }
            }
        }

        CancelUnpinned(handle);
        var folder = BlockFolder(handle);
        ForgetDiskUnder(folder);
        TryDelete(folder);
    }

    private void ClearMemoryCache()
    {
        lock (_readGate)
        {
            _hotIndex.Clear();
            _hotOrder.Clear();
            _cursors.Clear();
        }
    }

    private static void Forget(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<bool> ConsumeEnvelopeAsync(ChangeEnvelope envelope, bool followWait, CancellationToken cancellationToken)
    {
        if (envelope.Code < 0)
        {
            if (envelope.Code is -3 or -4 or -18)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                return false;
            }

            // -11 on this feed is the session being refused by the wrong channel.
            // Say so once, then wait. A full reload does not change the answer.
            if (envelope.Code is -11)
            {
                if (!_changeFeedStale)
                {
                    _changeFeedStale = true;
                    _log?.Invoke("MEGA refused the change feed.");
                }

                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                return false;
            }

            // -9 means this cursor is unknown. One quiet reload can replace it.
            // Repeating that fetch is what filled the activity log every few seconds.
            if (envelope.Code is -9 && !_changeFeedStale)
            {
                _changeFeedStale = true;
                await RefreshAsync(cancellationToken, report: false).ConfigureAwait(false);
                return true;
            }

            if (envelope.Code is -9 or -2)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                return false;
            }

            throw MegaException.FromCode(envelope.Code);
        }

        var changed = false;
        if (envelope.Packets.ValueKind == JsonValueKind.Array && envelope.Packets.GetArrayLength() > 0)
        {
            foreach (var packet in envelope.Packets.EnumerateArray())
            {
                changed |= ApplyAction(packet);
            }
        }

        if (!string.IsNullOrEmpty(envelope.Sequence))
        {
            lock (_gate)
            {
                _serverSequence = envelope.Sequence;
            }

            _changeFeedStale = false;
        }

        if (changed)
        {
            _log?.Invoke("Cloud Drive updated.");
            return true;
        }

        if (followWait && !string.IsNullOrEmpty(envelope.WaitUrl))
        {
            var waited = await PostTextAsync(envelope.WaitUrl, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(waited))
            {
                return false;
            }

            return await ConsumeEnvelopeAsync(ReadChangeEnvelope(waited), followWait: false, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrEmpty(envelope.Sequence))
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<string?> PostTextAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength == 0)
            {
                return "";
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static string ChangeFeedUrl(string sequence, string sessionId) =>
        "https://g.api.mega.co.nz/sc?sn=" + Uri.EscapeDataString(sequence)
        + "&ssl=1&sid=" + Uri.EscapeDataString(sessionId);

    private string CurrentSequence()
    {
        lock (_gate)
        {
            return _serverSequence ?? "";
        }
    }

    private static JsonElement EmptyArray() => JsonSerializer.Deserialize<JsonElement>("[]");

    private static string? ReadSequence(JsonElement element)
    {
        if (!element.TryGetProperty("sn", out var sequence))
        {
            return null;
        }

        if (sequence.ValueKind == JsonValueKind.String)
        {
            return sequence.GetString();
        }

        return sequence.ValueKind == JsonValueKind.Number ? sequence.GetRawText() : null;
    }

    private bool ApplyTree(JsonElement packet)
    {
        if (packet.TryGetProperty("ok", out var ownerKeys))
        {
            AbsorbShareKeys(ownerKeys);
        }

        var tree = packet;
        if (packet.TryGetProperty("t", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            tree = nested;
            if (nested.TryGetProperty("ok", out var nestedKeys))
            {
                AbsorbShareKeys(nestedKeys);
            }
        }

        if (!tree.TryGetProperty("f", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var nodes = new List<RemoteNode>();
        foreach (var item in files.EnumerateArray())
        {
            var node = ReadRemote(item);
            if (node == null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(node.ShareKeyField))
            {
                RememberShare(node.Handle, node.ShareKeyField);
            }

            nodes.Add(node);
        }

        DecryptNodes(nodes);
        lock (_gate)
        {
            var changed = false;
            foreach (var node in nodes)
            {
                changed |= PlaceNode(node);
            }

            changed |= DrainUnplaced();
            return changed;
        }
    }

    private bool ApplyDelete(JsonElement packet)
    {
        if (!packet.TryGetProperty("n", out var target))
        {
            return false;
        }

        var handles = new List<string>();
        if (target.ValueKind == JsonValueKind.String && target.GetString() is { Length: > 0 } one)
        {
            handles.Add(one);
        }
        else if (target.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in target.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } handle)
                {
                    handles.Add(handle);
                }
            }
        }

        if (handles.Count == 0)
        {
            return false;
        }

        lock (_gate)
        {
            var changed = false;
            foreach (var handle in handles)
            {
                _hidden.Remove(handle);
                _unplaced.Remove(handle);
                changed |= DropVisible(handle);
            }

            return changed;
        }
    }

    private bool PlaceNode(RemoteNode node)
    {
        if (node.Type is 3 or 4)
        {
            return Hide(node.Handle);
        }

        if (node.ParentHandle != null && _hidden.Contains(node.ParentHandle))
        {
            return Hide(node.Handle);
        }

        if (node.Type is not (0 or 1) || !node.Unlocked)
        {
            _unplaced.Remove(node.Handle);
            return false;
        }

        var parentKnown = !string.IsNullOrEmpty(node.ParentHandle)
            && (node.ParentHandle == RootHandle || _nodes.ContainsKey(node.ParentHandle));
        if (!parentKnown)
        {
            if (node.Type == 1 && _incomingShares.Contains(node.Handle))
            {
                node.DisplayParent = RootHandle;
            }
            else
            {
                _unplaced[node.Handle] = node;
                return DropVisible(node.Handle);
            }
        }

        return Show(node);
    }

    private bool DrainUnplaced()
    {
        var changed = false;
        for (var pass = 0; pass < 8 && _unplaced.Count > 0; pass++)
        {
            var progress = false;
            foreach (var node in _unplaced.Values.ToArray())
            {
                var parent = node.ParentHandle;
                var known = !string.IsNullOrEmpty(parent)
                    && (parent == RootHandle || _nodes.ContainsKey(parent) || _hidden.Contains(parent));
                var share = node.Type == 1 && node.Unlocked && _incomingShares.Contains(node.Handle);
                if (!known && !share)
                {
                    continue;
                }

                _unplaced.Remove(node.Handle);
                changed |= PlaceNode(node);
                progress = true;
            }

            if (!progress)
            {
                break;
            }
        }

        return changed;
    }

    private bool Show(RemoteNode node)
    {
        _unplaced.Remove(node.Handle);
        _hidden.Remove(node.Handle);
        if (_nodes.TryGetValue(node.Handle, out var existing)
            && existing.Type == node.Type
            && existing.Size == node.Size
            && string.Equals(existing.Name, node.Name, StringComparison.Ordinal)
            && string.Equals(ShownParent(existing), ShownParent(node), StringComparison.Ordinal)
            && KeysEqual(existing.RawKey, node.RawKey))
        {
            return false;
        }

        if (existing != null && (existing.Size != node.Size || !KeysEqual(existing.RawKey, node.RawKey)))
        {
            node.DownloadUrl = null;
            DiscardCached(node.Handle);
        }
        else if (existing != null)
        {
            node.DownloadUrl = existing.DownloadUrl;
            node.DownloadExpires = existing.DownloadExpires;
        }

        if (node.IsDirectory && node.RawKey != null)
        {
            _shareKeys[node.Handle] = node.RawKey.AsSpan(0, 16).ToArray();
        }

        _nodes[node.Handle] = node;
        return true;
    }

    private bool Hide(string handle)
    {
        var changed = DropVisible(handle);
        _hidden.Add(handle);
        _unplaced.Remove(handle);
        return changed;
    }

    private bool DropVisible(string handle)
    {
        if (string.IsNullOrEmpty(handle) || handle == RootHandle || !_nodes.ContainsKey(handle))
        {
            return false;
        }

        RemoveTree(handle);
        return true;
    }

    private static string ShownParent(RemoteNode node) => node.DisplayParent ?? node.ParentHandle ?? "";

    private static bool KeysEqual(byte[]? left, byte[]? right)
    {
        if (left == null || right == null)
        {
            return left == null && right == null;
        }

        return left.AsSpan().SequenceEqual(right);
    }

    private void MarkHidden(List<RemoteNode> raw)
    {
        var byHandle = new Dictionary<string, RemoteNode>(StringComparer.Ordinal);
        foreach (var node in raw)
        {
            byHandle[node.Handle] = node;
        }

        foreach (var node in raw)
        {
            if (node.Type is 3 or 4 || LivesIn(node, byHandle, 3) || LivesIn(node, byHandle, 4))
            {
                _hidden.Add(node.Handle);
            }
        }
    }

    private static RemoteNode? ReadRemote(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("h", out var handleValue)
            || handleValue.GetString() is not { Length: > 0 } handle)
        {
            return null;
        }

        return new RemoteNode
        {
            Handle = handle,
            ParentHandle = item.TryGetProperty("p", out var parent) ? parent.GetString() : null,
            Type = item.TryGetProperty("t", out var type) && type.TryGetInt32(out var parsedType) ? parsedType : 0,
            Size = item.TryGetProperty("s", out var size) && size.TryGetInt64(out var parsed) ? parsed : 0,
            Modified = item.TryGetProperty("ts", out var stamp) && stamp.TryGetInt64(out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : DateTimeOffset.UnixEpoch,
            KeyField = item.TryGetProperty("k", out var key) ? key.GetString() : null,
            AttributeField = item.TryGetProperty("a", out var attributes) ? attributes.GetString() : null,
            ShareKeyField = item.TryGetProperty("sk", out var share) ? share.GetString() : null,
        };
    }

    private void LoadShareKeys(JsonElement response, List<RemoteNode> nodes)
    {
        _shareKeys.Clear();
        _incomingShares.Clear();
        if (_masterKey == null)
        {
            return;
        }

        if (response.TryGetProperty("ok", out var ownerKeys))
        {
            AbsorbShareKeys(ownerKeys);
        }

        foreach (var node in nodes)
        {
            if (!string.IsNullOrEmpty(node.ShareKeyField))
            {
                RememberShare(node.Handle, node.ShareKeyField);
            }
        }
    }

    private void AbsorbShareKeys(JsonElement ownerKeys)
    {
        if (ownerKeys.ValueKind != JsonValueKind.Array || _masterKey == null)
        {
            return;
        }

        foreach (var item in ownerKeys.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("h", out var handleValue)
                || handleValue.GetString() is not { } handle
                || !item.TryGetProperty("k", out var keyValue)
                || keyValue.GetString() is not { } keyText)
            {
                continue;
            }

            RememberShare(handle, keyText);
        }
    }

    private void RememberShare(string handle, string keyText)
    {
        try
        {
            var cipher = MegaCodec.FromBase64(keyText);
            byte[] plain;
            if (cipher.Length > 32 && _rsa is { } shareRsa)
            {
                plain = MegaCrypto.RsaRawDecrypt(cipher, shareRsa.Exponent, shareRsa.Modulus);
            }
            else
            {
                plain = MegaCrypto.AesEcbCrypt(Align(cipher), _masterKey!, encrypt: false);
            }

            if (plain.Length >= 16 && !plain.AsSpan(0, 16).SequenceEqual(new byte[16]))
            {
                _shareKeys[handle] = plain[..16];
                _incomingShares.Add(handle);
            }
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException or MegaException)
        {
            _log?.Invoke($"A share key for {handle} could not be opened.");
        }
    }

    private void DecryptNodes(List<RemoteNode> nodes)
    {
        var pending = new List<RemoteNode>(nodes);
        var guard = 0;
        while (pending.Count > 0 && guard++ < 8)
        {
            var next = new List<RemoteNode>();
            foreach (var node in pending)
            {
                if (node.Type is 2 or 3 or 4)
                {
                    node.Unlocked = true;
                    node.Name = node.Type switch
                    {
                        2 => "Cloud Drive",
                        3 => "Inbox",
                        _ => "Rubbish Bin",
                    };
                    continue;
                }

                if (TryUnlock(node))
                {
                    if (node.IsDirectory && node.RawKey != null)
                    {
                        _shareKeys[node.Handle] = node.RawKey.AsSpan(0, 16).ToArray();
                    }
                }
                else
                {
                    next.Add(node);
                }
            }

            if (next.Count == pending.Count)
            {
                break;
            }

            pending = next;
        }
    }

    private bool TryUnlock(RemoteNode node)
    {
        if (string.IsNullOrEmpty(node.KeyField) || string.IsNullOrEmpty(node.AttributeField))
        {
            return false;
        }

        foreach (var (id, cipher) in SplitKeys(node.KeyField))
        {
            foreach (var aesKey in CandidateKeys(id))
            {
                if (cipher.Length > 32)
                {
                    if (_rsa == null)
                    {
                        continue;
                    }

                    try
                    {
                        var rsa = _rsa!.Value;
                        var decrypted = MegaCrypto.RsaRawDecrypt(cipher, rsa.Exponent, rsa.Modulus);
                        var take = node.IsDirectory ? 16 : 32;
                        if (decrypted.Length < take || !AcceptKey(node, decrypted[..take]))
                        {
                            continue;
                        }

                        return true;
                    }
                    catch (System.Security.Cryptography.CryptographicException)
                    {
                        continue;
                    }
                }

                var expected = node.IsDirectory ? 16 : 32;
                var aligned = Align(cipher);
                if (aligned.Length != expected)
                {
                    continue;
                }

                var raw = MegaCrypto.AesEcbCrypt(aligned, aesKey, encrypt: false);
                if (AcceptKey(node, raw))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool AcceptKey(RemoteNode node, byte[] raw)
    {
        if (MegaCrypto.IsRejectedKey(raw, node.IsDirectory))
        {
            return false;
        }

        byte[] attributeCipher;
        try
        {
            attributeCipher = MegaCodec.FromBase64(node.AttributeField!);
        }
        catch (FormatException)
        {
            return false;
        }

        var name = MegaCrypto.DecryptName(attributeCipher, MegaCrypto.AttributeKey(raw, node.IsDirectory));
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        node.RawKey = raw;
        node.Name = name;
        node.Unlocked = true;
        if (!node.IsDirectory)
        {
            MegaCrypto.GetFileParts(raw, out var aes, out var nonce, out var mac);
            node.AesKey = aes;
            node.Nonce = nonce;
            node.MetaMac = mac;
        }

        return true;
    }

    private IEnumerable<byte[]> CandidateKeys(string? id)
    {
        if (_masterKey != null && (id == null || id == _user || id.Length == 11))
        {
            yield return _masterKey;
        }

        byte[]? share = null;
        if (id != null && _shareKeys.TryGetValue(id, out share))
        {
            yield return share;
        }

        if (id != null && id != _user)
        {
            foreach (var extra in _shareKeys.Values)
            {
                if (share == null || !extra.AsSpan().SequenceEqual(share))
                {
                    yield return extra;
                }
            }
        }
    }

    private static IEnumerable<(string? Id, byte[] Key)> SplitKeys(string field)
    {
        if (field.Length is 22 or 43)
        {
            yield return (null, MegaCodec.FromBase64(field));
            yield break;
        }

        foreach (var part in field.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 || colon >= part.Length - 1)
            {
                yield return (null, MegaCodec.FromBase64(part));
                continue;
            }

            yield return (part[..colon], MegaCodec.FromBase64(part[(colon + 1)..]));
        }
    }

    private List<RemoteNode> BuildVisible(List<RemoteNode> raw)
    {
        var byHandle = raw.ToDictionary(node => node.Handle, StringComparer.Ordinal);
        var root = raw.FirstOrDefault(node => node.Type == 2);
        if (root == null)
        {
            throw new MegaException("MEGA did not return a Cloud Drive.");
        }

        RootHandle = root.Handle;
        var children = raw.Where(node => node.ParentHandle != null)
            .GroupBy(node => node.ParentHandle!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var visible = new HashSet<string>(StringComparer.Ordinal);

        void Walk(string handle)
        {
            if (!visible.Add(handle) || !children.TryGetValue(handle, out var list))
            {
                return;
            }

            foreach (var child in list)
            {
                if (child.Unlocked)
                {
                    Walk(child.Handle);
                }
            }
        }

        root.Unlocked = true;
        Walk(root.Handle);

        foreach (var node in raw.Where(node => node.Unlocked && node.Type == 1 && !visible.Contains(node.Handle)))
        {
            if (LivesIn(node, byHandle, 3) || LivesIn(node, byHandle, 4))
            {
                continue;
            }

            node.DisplayParent = root.Handle;
            Walk(node.Handle);
        }

        return raw.Where(node => visible.Contains(node.Handle)).ToList();
    }

    private static bool LivesIn(RemoteNode node, Dictionary<string, RemoteNode> byHandle, int type)
    {
        var guard = 0;
        var current = node;
        while (current.ParentHandle != null && byHandle.TryGetValue(current.ParentHandle, out var parent) && guard++ < 64)
        {
            if (parent.Type == type)
            {
                return true;
            }

            if (parent.Type == 2)
            {
                return false;
            }

            current = parent;
        }

        return false;
    }

    private void Remember(RemoteNode node, byte[] rawKey, bool folder)
    {
        node.RawKey = rawKey;
        node.Unlocked = true;
        if (!folder)
        {
            MegaCrypto.GetFileParts(rawKey, out var aes, out var nonce, out var mac);
            node.AesKey = aes;
            node.Nonce = nonce;
            node.MetaMac = mac;
        }

        lock (_gate)
        {
            _nodes[node.Handle] = node;
        }
    }

    private void RemoveTree(string handle)
    {
        if (!_nodes.Remove(handle, out var node))
        {
            return;
        }

        var children = _nodes.Values.Where(item => item.ParentHandle == handle || item.DisplayParent == handle).Select(item => item.Handle).ToArray();
        foreach (var child in children)
        {
            RemoveTree(child);
        }

        DiscardCached(node.Handle);
    }

    private CloudNode ToCloud(RemoteNode node) => new()
    {
        Handle = node.Handle,
        ParentHandle = node.DisplayParent ?? node.ParentHandle ?? RootHandle ?? "",
        Name = node.Name ?? node.Handle,
        IsDirectory = node.IsDirectory,
        Size = node.Size,
        Modified = node.Modified,
    };

    private RemoteNode ReadCreatedNode(JsonElement response, string parent, string name, bool isDirectory, long size)
    {
        var created = ReadCreatedNodeInfo(response, size);
        return new RemoteNode
        {
            Handle = created.Handle,
            ParentHandle = parent,
            DisplayParent = parent,
            Type = isDirectory ? 1 : 0,
            Name = name,
            Size = created.Size,
            Modified = DateTimeOffset.UtcNow,
            Unlocked = true,
        };
    }

    internal readonly record struct CreatedNodeInfo(string Handle, long Size);

    // A file put can come back as {f:[node]}, as a node array, or as [seqtag, {f:[node]}].
    // TryGetProperty throws when the element is an array, and that used to fail the close.
    internal static CreatedNodeInfo ReadCreatedNodeInfo(JsonElement response, long size)
    {
        string? handle = null;
        var error = 0;
        ReadCreated(response, 0, ref handle, ref size, ref error);
        if (handle != null)
        {
            return new CreatedNodeInfo(handle, size);
        }

        if (error < 0)
        {
            throw MegaException.FromCode(error);
        }

        throw new MegaException("MEGA created the item but did not return its id.");
    }

    private static void ReadCreated(JsonElement element, int depth, ref string? handle, ref long size, ref int error)
    {
        if (handle != null || depth > 6)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("f", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in files.EnumerateArray())
                    {
                        if (TakeNode(item, ref handle, ref size, bareHandle: true))
                        {
                            return;
                        }
                    }
                }

                if (TakeNode(element, ref handle, ref size, bareHandle: false))
                {
                    return;
                }

                if (element.TryGetProperty("e", out var errors))
                {
                    var code = NodeError(errors);
                    if (code < 0 && error == 0)
                    {
                        error = code;
                    }
                }

                if (element.TryGetProperty("fh", out var fileHandles) && fileHandles.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in fileHandles.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text)
                        {
                            continue;
                        }

                        var split = text.IndexOf(':');
                        if (split > 0)
                        {
                            handle = text[..split];
                            return;
                        }
                    }
                }

                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        ReadCreated(property.Value, depth + 1, ref handle, ref size, ref error);
                        if (handle != null)
                        {
                            return;
                        }
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ReadCreated(item, depth + 1, ref handle, ref size, ref error);
                    if (handle != null)
                    {
                        return;
                    }
                }

                break;

            case JsonValueKind.Number:
                if (element.TryGetInt32(out var numeric) && numeric < 0 && error == 0)
                {
                    error = numeric;
                }

                break;
        }
    }

    private static bool TakeNode(JsonElement item, ref string? handle, ref long size, bool bareHandle)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!item.TryGetProperty("h", out var value) || value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } created)
        {
            return false;
        }

        if (!bareHandle && !item.TryGetProperty("t", out _) && !item.TryGetProperty("a", out _) && !item.TryGetProperty("s", out _) && !item.TryGetProperty("k", out _))
        {
            return false;
        }

        handle = created;
        if (item.TryGetProperty("s", out var reported) && reported.TryGetInt64(out var reportedSize))
        {
            size = reportedSize;
        }

        return true;
    }

    // Same put as a folder. v makes MEGA return the new file as an array, which the close then failed to read.
    internal static JsonObject FilePutRequest(string parent, JsonObject node) => new()
    {
        ["a"] = "p",
        ["t"] = parent,
        ["n"] = new JsonArray(node),
    };

    // A new folder needs its own node handle. MEGA rejects the put when that field is missing.
    // "xxxxxxxx" is the placeholder the server replaces; the assigned handle comes back in f[].h.
    internal static JsonObject FolderPutRequest(string parent, string attributes, string encryptedKey) => new()
    {
        ["a"] = "p",
        ["t"] = parent,
        ["n"] = new JsonArray(new JsonObject
        {
            ["h"] = "xxxxxxxx",
            ["t"] = 1,
            ["a"] = attributes,
            ["k"] = encryptedKey,
        }),
    };

    private static int NodeError(JsonElement errors)
    {
        if (errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errors.EnumerateArray())
            {
                if (item.TryGetInt32(out var code) && code < 0)
                {
                    return code;
                }
            }
        }
        else if (errors.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in errors.EnumerateObject())
            {
                if (item.Value.TryGetInt32(out var code) && code < 0)
                {
                    return code;
                }
            }
        }

        return 0;
    }

    private async Task<JsonElement> InvokeAsync(JsonObject command, CancellationToken cancellationToken)
    {
        var payload = "[" + command.ToJsonString() + "]";
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var id = Interlocked.Increment(ref _sequence);
            var url = $"https://g.api.mega.co.nz/cs?id={id}";
            if (_sid != null)
            {
                url += "&sid=" + Uri.EscapeDataString(_sid);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(8, attempt + 1)), cancellationToken).ConfigureAwait(false);
                continue;
            }

            JsonElement body;
            try
            {
                body = JsonSerializer.Deserialize<JsonElement>(text);
            }
            catch (JsonException)
            {
                throw new MegaException("MEGA returned an unreadable response.");
            }

            if (body.ValueKind == JsonValueKind.Number)
            {
                await HandleNumericAsync(body.GetInt32(), attempt, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() == 0)
            {
                throw new MegaException("MEGA returned an empty response.");
            }

            var first = body[0];
            if (first.ValueKind == JsonValueKind.Number && first.TryGetInt32(out var code) && code < 0)
            {
                await HandleNumericAsync(code, attempt, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return first.Clone();
        }

        throw new MegaException("MEGA kept asking to retry.");
    }

    private static async Task HandleNumericAsync(int code, int attempt, CancellationToken cancellationToken)
    {
        if (code is -3 or -4)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            return;
        }

        throw MegaException.FromCode(code);
    }

    private void EnsureReady()
    {
        if (_sid == null || _masterKey == null)
        {
            throw new MegaException("Sign in to MEGA first.");
        }
    }

    private static string Required(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var value) && value.GetString() is { } text && text.Length > 0)
        {
            return text;
        }

        throw new MegaException("MEGA returned an incomplete login.");
    }

    private static byte[] Align(byte[] data)
    {
        if (data.Length % 16 == 0)
        {
            return data;
        }

        var padded = new byte[(data.Length + 15) & ~15];
        data.CopyTo(padded, 0);
        return padded;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NimboMount",
        "blocks");

    internal struct StreamCursor
    {
        public const int BlockBytes = 1024 * 1024;
        public const int AheadAfterBytes = 256 * 1024;
        public const int AheadBlocks = 8;

        private bool _open;
        private long _end;
        private long _run;

        public readonly record struct Step(bool Prefetch, bool Jumped);

        public Step Note(long offset, int count)
        {
            var continued = _open && offset <= _end && offset >= _end - BlockBytes;
            var jumped = _open && !continued;
            if (!continued)
            {
                _run = count;
                _end = offset + count;
            }
            else if (offset + count > _end)
            {
                _run += offset + count - _end;
                _end = offset + count;
            }

            _open = true;
            // Stay inside the first block on a short open or a scanner probe.
            // Prefetch begins once playback has moved into the following block.
            return new Step(_run >= AheadAfterBytes && _end > BlockBytes, jumped);
        }
    }

    private sealed class BlockFetch
    {
        public Task<byte[]> Work { get; set; } = System.Threading.Tasks.Task.FromResult(Array.Empty<byte>());

        public CancellationTokenSource Cancel { get; } = new();

        public int Pins;
    }

    private sealed class CachedBlock(string key, byte[] data)
    {
        public string Key { get; } = key;

        public byte[] Data { get; } = data;
    }

    private sealed class DiskBlock(string path, long length)
    {
        public string Path { get; } = path;

        public long Length { get; set; } = length;
    }

    private sealed class RemoteNode
    {
        public required string Handle { get; init; }

        public string? ParentHandle { get; set; }

        public string? DisplayParent { get; set; }

        public int Type { get; init; }

        public long Size { get; set; }

        public DateTimeOffset Modified { get; set; }

        public string? KeyField { get; init; }

        public string? AttributeField { get; init; }

        public string? ShareKeyField { get; init; }

        public string? Name { get; set; }

        public bool Unlocked { get; set; }

        public byte[]? RawKey { get; set; }

        public byte[]? AesKey { get; set; }

        public byte[]? Nonce { get; set; }

        public byte[]? MetaMac { get; set; }

        public string? DownloadUrl { get; set; }

        public DateTimeOffset DownloadExpires { get; set; }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public bool IsDirectory => Type != 0;
    }

    private readonly record struct BigIntegerPair(System.Numerics.BigInteger Exponent, System.Numerics.BigInteger Modulus);

    private sealed class StreamingUpload : IUploadSession
    {
        private readonly MegaClient _client;
        private readonly long _size;
        private readonly string _url;
        private readonly byte[] _aesKey;
        private readonly byte[] _nonce;
        private readonly MegaCrypto.ChunkMacBuilder _mac;
        private readonly object _gate = new();
        private long _next;
        private string? _completion;
        private bool _abandoned;
        private bool _completed;

        public StreamingUpload(MegaClient client, long size, string url, byte[] aesKey, byte[] nonce)
        {
            _client = client;
            _size = size;
            _url = url;
            _aesKey = aesKey;
            _nonce = nonce;
            _mac = new MegaCrypto.ChunkMacBuilder(aesKey, nonce);
        }

        public async Task SendAllAsync(string plainPath, Action<long>? onBytesSent, CancellationToken cancellationToken)
        {
            await using var input = FileRetry.Open(plainPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.SequentialScan);
            var inFlight = new List<(int Length, Task Task)>();
            long offset = 0;
            long reported = 0;
            try
            {
                while (offset < _size || inFlight.Count > 0)
                {
                    while (inFlight.Count < MegaCrypto.UploadConnections && offset < _size)
                    {
                        var length = MegaCrypto.UploadSpan(offset, _size, _size, MegaCrypto.UploadPostBytes);
                        if (length <= 0)
                        {
                            break;
                        }

                        var plain = new byte[length];
                        input.Position = offset;
                        await input.ReadExactlyAsync(plain, cancellationToken).ConfigureAwait(false);
                        var task = WriteChunkAsync(offset, plain, cancellationToken);
                        inFlight.Add((length, task));
                        offset += length;
                    }

                    if (inFlight.Count == 0)
                    {
                        break;
                    }

                    var doneTask = await Task.WhenAny(inFlight.Select(item => item.Task)).ConfigureAwait(false);
                    var index = inFlight.FindIndex(item => item.Task == doneTask);
                    var done = inFlight[index];
                    inFlight.RemoveAt(index);
                    await done.Task.ConfigureAwait(false);
                    reported += done.Length;
                    onBytesSent?.Invoke(reported);
                }
            }
            finally
            {
                foreach (var pending in inFlight)
                {
                    try
                    {
                        await pending.Task.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        public async Task WriteChunkAsync(long offset, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
        {
            var length = plaintext.Length;
            byte[] cipher;
            lock (_gate)
            {
                if (_abandoned || _completed)
                {
                    throw new MegaException("The upload was cancelled.");
                }

                if (offset != _next || !MegaCrypto.CoversWholeChunks(offset, length, _size))
                {
                    throw new MegaException("Upload chunk is not on a MEGA boundary.");
                }

                cipher = plaintext.ToArray();
                MegaCrypto.CryptCtr(cipher, _aesKey, _nonce, offset);
                long cursor = offset;
                var end = offset + length;
                while (cursor < end)
                {
                    var chunk = MegaCrypto.ChunkLength(cursor, _size);
                    _mac.Add(cipher.AsSpan((int)(cursor - offset), chunk));
                    cursor += chunk;
                }

                _next = end;
            }

            var handle = await _client.PostChunkAsync(_url, offset, cipher, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_abandoned || _completed)
                {
                    throw new MegaException("The upload was cancelled.");
                }

                if (!string.IsNullOrEmpty(handle))
                {
                    _completion = handle;
                }
            }
        }

        public Task<CloudNode> CompleteAsync(string parentHandle, string name, string? replaceHandle, CancellationToken cancellationToken)
        {
            string completion;
            byte[] fileKey;
            lock (_gate)
            {
                if (_abandoned || _completed || _next != _size || string.IsNullOrEmpty(_completion))
                {
                    throw new MegaException("The upload is not finished.");
                }

                _completed = true;
                completion = _completion;
                fileKey = MegaCrypto.PackFileKey(_aesKey, _nonce, _mac.Finish());
            }

            return _client.PublishFileAsync(parentHandle, name, replaceHandle, _size, completion, _aesKey, fileKey, cancellationToken);
        }

        public void Abandon()
        {
            lock (_gate)
            {
                _abandoned = true;
            }
        }
    }
}
