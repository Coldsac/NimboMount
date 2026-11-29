using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NimboMount.Drive;
using NimboMount.Mega;
using Xunit;

namespace NimboMount.Tests;

public class ProtocolTests
{
    [Fact]
    public void AttributesRoundTrip()
    {
        var key = Enumerable.Range(1, 16).Select(value => (byte)value).ToArray();
        var cipher = MegaCrypto.EncryptAttributes("quarterly \"report\" / final", key);
        var name = MegaCrypto.DecryptName(cipher, key);
        Assert.Equal("quarterly \"report\" / final", name);
    }

    [Fact]
    public void CounterModeRoundTripsAtAnOffset()
    {
        var key = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var nonce = Enumerable.Range(0, 8).Select(value => (byte)(value + 3)).ToArray();
        var plain = Encoding.UTF8.GetBytes("hello mega block that is longer than sixteen bytes");
        var cipher = plain.ToArray();
        MegaCrypto.CryptCtr(cipher, key, nonce, 5);
        Assert.NotEqual(plain, cipher);
        MegaCrypto.CryptCtr(cipher, key, nonce, 5);
        Assert.Equal(plain, cipher);
    }

    [Fact]
    public void CounterModeUsesTheMegaBlockCounter()
    {
        var key = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var nonce = Enumerable.Range(0, 8).Select(value => (byte)(value + 3)).ToArray();
        const long offset = 16 * 300 + 5;
        var plain = new byte[40];
        for (var i = 0; i < plain.Length; i++)
        {
            plain[i] = (byte)(i + 1);
        }

        var cipher = plain.ToArray();
        MegaCrypto.CryptCtr(cipher, key, nonce, offset);
        for (var i = 0; i < plain.Length; i++)
        {
            var index = (offset + i) / 16;
            var counter = new byte[16];
            nonce.CopyTo(counter, 0);
            counter[8] = (byte)(index >> 56);
            counter[9] = (byte)(index >> 48);
            counter[10] = (byte)(index >> 40);
            counter[11] = (byte)(index >> 32);
            counter[12] = (byte)(index >> 24);
            counter[13] = (byte)(index >> 16);
            counter[14] = (byte)(index >> 8);
            counter[15] = (byte)index;
            var stream = MegaCrypto.AesEcbCrypt(counter, key, encrypt: true);
            var expected = (byte)(plain[i] ^ stream[(int)((offset + i) % 16)]);
            Assert.Equal(expected, cipher[i]);
        }
    }

    [Fact]
    public void FileKeyPacksTheMacAndNonce()
    {
        var aes = Enumerable.Range(0, 16).Select(value => (byte)(value + 1)).ToArray();
        var nonce = Enumerable.Range(0, 8).Select(value => (byte)(20 + value)).ToArray();
        var mac = Enumerable.Range(0, 8).Select(value => (byte)(40 + value)).ToArray();
        var packed = MegaCrypto.PackFileKey(aes, nonce, mac);
        MegaCrypto.GetFileParts(packed, out var aesKey, out var packedNonce, out var packedMac);
        Assert.Equal(aes, aesKey);
        Assert.Equal(nonce, packedNonce);
        Assert.Equal(mac, packedMac);
        Assert.False(MegaCrypto.IsRejectedKey(packed, folder: false));
    }

    [Fact]
    public void ChunkMacAgreesForABufferAndAStream()
    {
        var key = Enumerable.Range(0, 16).Select(value => (byte)(7 + value)).ToArray();
        var nonce = new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 };
        var data = new byte[300_000];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 17);
        }

        MegaCrypto.CryptCtr(data, key, nonce, 0);
        var fromSpan = MegaCrypto.ChunkMac(data, key, nonce);
        using var stream = new MemoryStream(data);
        var fromStream = MegaCrypto.ChunkMac(stream, key, nonce);
        Assert.Equal(8, fromSpan.Length);
        Assert.Equal(fromSpan, fromStream);
    }

    [Fact]
    public void ChunkBoundariesGrowUntilOneMegabyte()
    {
        long offset = 0;
        var chunk = 128 * 1024;
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(chunk, MegaCrypto.ChunkSizeAt(offset));
            offset += chunk;
            if (chunk < 1024 * 1024)
            {
                chunk += 128 * 1024;
            }
        }

        Assert.Equal(1024 * 1024, MegaCrypto.ChunkSizeAt(offset));
        Assert.Equal(1024 * 1024, MegaCrypto.ChunkSizeAt(offset + (1024 * 1024)));
        Assert.Equal(50, MegaCrypto.ChunkLength(0, 50));
        Assert.Equal(128 * 1024, MegaCrypto.ChunkLength(0, 300_000));
        Assert.Equal(300_000 - (128 * 1024), MegaCrypto.ChunkLength(128 * 1024, 300_000));
    }

    [Fact]
    public void IncrementalChunkMacMatchesTheWholeFile()
    {
        var key = Enumerable.Range(0, 16).Select(value => (byte)(7 + value)).ToArray();
        var nonce = new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 };
        var data = new byte[300_000];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 17);
        }

        MegaCrypto.CryptCtr(data, key, nonce, 0);
        var builder = new MegaCrypto.ChunkMacBuilder(key, nonce);
        long offset = 0;
        while (offset < data.Length)
        {
            var length = MegaCrypto.ChunkLength(offset, data.Length);
            builder.Add(data.AsSpan((int)offset, length));
            offset += length;
        }

        Assert.Equal(MegaCrypto.ChunkMac(data, key, nonce), builder.Finish());
    }

    [Fact]
    public void UploadSpanStopsAtTheBytesAlreadyWritten()
    {
        Assert.Equal(128 * 1024, MegaCrypto.UploadSpan(0, 300_000, 200 * 1024, MegaCrypto.UploadPostBytes));
        Assert.Equal(300_000, MegaCrypto.UploadSpan(0, 300_000, 300_000, MegaCrypto.UploadPostBytes));
        const long big = 64L * 1024 * 1024;
        var first = MegaCrypto.UploadSpan(0, big, big, MegaCrypto.UploadPostBytes);
        Assert.InRange(first, MegaCrypto.UploadPostBytes - (1024 * 1024), MegaCrypto.UploadPostBytes);
        Assert.True(MegaCrypto.CoversWholeChunks(0, first, big));
        var second = MegaCrypto.UploadSpan(first, big, big, MegaCrypto.UploadPostBytes);
        Assert.Equal(MegaCrypto.UploadPostBytes, second);
        Assert.Equal(0, MegaCrypto.UploadSpan(first, big, first, MegaCrypto.UploadPostBytes));
    }

    [Fact]
    public void CounterModeFeedsAFastUpload()
    {
        var data = new byte[32 * 1024 * 1024];
        data[0] = 9;
        data[^1] = 4;
        var key = Enumerable.Range(0, 16).Select(value => (byte)(value + 1)).ToArray();
        var nonce = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var started = Stopwatch.GetTimestamp();
        MegaCrypto.CryptCtr(data, key, nonce, 0);
        MegaCrypto.ChunkMac(data, key, nonce);
        var seconds = (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency;
        var megabytesPerSecond = data.Length / 1024d / 1024d / seconds;
        Assert.True(megabytesPerSecond >= 200, megabytesPerSecond.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void UploadMeterKeepsSpeedAndDropsFinishedFiles()
    {
        long now = 0;
        var meter = new UploadMeter(() => now);
        meter.Apply(new UploadSample("a", "movie.mkv", 0, 2_000, true));
        now = Stopwatch.Frequency;
        meter.Apply(new UploadSample("a", "movie.mkv", 1_500, 2_000, true));
        meter.Apply(new UploadSample("b", "notes.txt", 20, 20, true));
        var views = meter.Snapshot();
        Assert.Equal(2, views.Length);
        var movie = Assert.Single(views, view => view.Name == "movie.mkv");
        Assert.Equal(1_500, movie.Sent);
        Assert.InRange(movie.BytesPerSecond, 1_400, 1_600);
        Assert.Equal("75% · 1.5 KB/s", UploadCaption.Detail(movie.Sent, movie.Total, movie.BytesPerSecond));
        meter.Apply(new UploadSample("a", "movie.mkv", 0, 0, false));
        Assert.Equal("notes.txt", Assert.Single(meter.Snapshot()).Name);
    }

    [Fact]
    public void TrayTipNamesTheUploadAndStaysShort()
    {
        var one = new UploadView("movie.mkv", 420_000, 1_000_000, 1.5d * 1024 * 1024);
        var tip = UploadCaption.Tray([one]);
        Assert.Contains("movie.mkv", tip);
        Assert.Contains("42%", tip);
        Assert.Contains("1.5 MB/s", tip);
        Assert.True(tip.Length <= 127);
        var longName = new UploadView(new string('n', 200) + ".mkv", 10, 100, double.NaN);
        Assert.Equal(127, UploadCaption.Tray([longName]).Length);
        Assert.Equal("NimboMount", UploadCaption.Tray([]));
        Assert.Equal("10%", UploadCaption.Detail(10, 100, double.NaN));
    }

    [Fact]
    public void PasswordKeyV2IsStable()
    {
        var salt = new byte[16];
        salt[0] = 4;
        var first = MegaCrypto.DerivePasswordKeyV2("correct horse", salt);
        var second = MegaCrypto.DerivePasswordKeyV2("correct horse", salt);
        Assert.Equal(32, first.Length);
        Assert.Equal(first, second);
        Assert.NotEqual(first, MegaCrypto.DerivePasswordKeyV2("other horse", salt));
    }

    [Fact]
    public void PasswordKeyV1IsStable()
    {
        var first = MegaCrypto.DerivePasswordKeyV1("legacy-pass");
        var second = MegaCrypto.DerivePasswordKeyV1("legacy-pass");
        Assert.Equal(16, first.Length);
        Assert.Equal(first, second);
        var hash = MegaCrypto.UserHashV1("user@example.com", first);
        Assert.False(string.IsNullOrEmpty(hash));
        Assert.Equal(hash, MegaCrypto.UserHashV1("user@example.com", first));
    }

    [Fact]
    public void FilePutReadsANodeOutOfAnArray()
    {
        var node = new JsonObject { ["h"] = "upload", ["t"] = 0, ["a"] = "attr", ["k"] = "key" };
        var request = MegaClient.FilePutRequest("ParentHd", node);
        Assert.Equal("p", request["a"]!.GetValue<string>());
        Assert.Equal("ParentHd", request["t"]!.GetValue<string>());
        Assert.False(request.ContainsKey("v"));

        var listed = Parse("""{"f":[{"h":"AbCdEfGh","s":12}]}""");
        var fromList = MegaClient.ReadCreatedNodeInfo(listed, 9);
        Assert.Equal("AbCdEfGh", fromList.Handle);
        Assert.Equal(12, fromList.Size);

        Assert.Equal("NodeHandle", MegaClient.ReadCreatedNodeInfo(Parse("""[{"h":"NodeHandle","t":0,"s":4}]"""), 1).Handle);
        Assert.Equal("Wrapped99", MegaClient.ReadCreatedNodeInfo(Parse("""["seq",{"f":[{"h":"Wrapped99","s":8}]}]"""), 1).Handle);
        Assert.Equal("AfterZero", MegaClient.ReadCreatedNodeInfo(Parse("""[0,{"f":[{"h":"AfterZero","t":0}]}]"""), 3).Handle);
        Assert.Equal("FromFh", MegaClient.ReadCreatedNodeInfo(Parse("""{"fh":["FromFh:file-id"]}"""), 3).Handle);

        var rejected = Assert.Throws<MegaException>(() => MegaClient.ReadCreatedNodeInfo(Parse("[-17]"), 1));
        Assert.Equal(-17, rejected.Code);
        var named = Assert.Throws<MegaException>(() => MegaClient.ReadCreatedNodeInfo(Parse("""{"e":[-12]}"""), 1));
        Assert.Equal(-12, named.Code);
    }

    [Fact]
    public void WebFileAppearsRenamesAndDeletes()
    {
        var master = MasterKey();
        using var client = new MegaClient();
        client.SeedTree(master, "userhandle1", "root00001");
        var added = Tree(FileNode(master, "file0001", "root00001", "notes.txt", 12));
        Assert.True(client.ApplyAction(added));
        Assert.False(client.ApplyAction(added));
        var snapshot = client.Snapshot();
        Assert.Contains(snapshot, node => node.Name == "notes.txt" && node.ParentHandle == "root00001" && node.Size == 12);

        Assert.True(client.ApplyAction(Tree(FileNode(master, "file0001", "root00001", "renamed.txt", 12))));
        snapshot = client.Snapshot();
        Assert.Contains(snapshot, node => node.Name == "renamed.txt" && node.Handle == "file0001");
        Assert.DoesNotContain(snapshot, node => node.Name == "notes.txt");

        Assert.True(client.ApplyAction(Parse("""{"a":"d","n":["file0001"]}""")));
        Assert.DoesNotContain(client.Snapshot(), node => node.Handle == "file0001");
    }

    [Fact]
    public void InboxChildrenStayOffTheDrive()
    {
        var master = MasterKey();
        using var client = new MegaClient();
        client.SeedTree(master, "userhandle1", "root00001");
        Assert.True(client.ApplyAction(Tree(FileNode(master, "keep0001", "root00001", "visible.txt", 3))));
        Assert.False(client.ApplyAction(Tree(
            FileNode(master, "secret01", "inbox0001", "secret.txt", 9),
            """{"h":"inbox0001","t":3}""")));
        var snapshot = client.Snapshot();
        Assert.Contains(snapshot, node => node.Name == "visible.txt");
        Assert.DoesNotContain(snapshot, node => node.Name == "secret.txt" || node.Name == "Inbox");

        Assert.True(client.ApplyAction(Tree(FileNode(master, "keep0001", "inbox0001", "visible.txt", 3))));
        Assert.DoesNotContain(client.Snapshot(), node => node.Name == "visible.txt" || node.Name == "secret.txt");
    }

    [Fact]
    public void ChangeEnvelopeReadsCursorWaitAndPackets()
    {
        var stale = MegaClient.ReadChangeEnvelope("-9");
        Assert.Equal(-9, stale.Code);
        Assert.Equal(0, stale.Packets.GetArrayLength());

        var waiting = MegaClient.ReadChangeEnvelope("""{"w":"https://g.api.mega.co.nz/w/abc"}""");
        Assert.Equal(0, waiting.Code);
        Assert.Equal("https://g.api.mega.co.nz/w/abc", waiting.WaitUrl);
        Assert.Null(waiting.Sequence);

        var ready = MegaClient.ReadChangeEnvelope("""{"sn":"abc","a":[{"a":"u"}]}""");
        Assert.Equal("abc", ready.Sequence);
        Assert.Equal(1, ready.Packets.GetArrayLength());
        Assert.Null(ready.WaitUrl);

        var feed = MegaClient.ChangeFeedUrl("Gt-009Sr-XA", "session/id");
        Assert.Contains("/sc?sn=Gt-009Sr-XA&ssl=1&", feed);
        Assert.Contains("sid=session%2Fid", feed);
        Assert.DoesNotContain("/wsc", feed);
        Assert.DoesNotContain("id=Gt-009Sr-XA", feed);
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static byte[] MasterKey()
    {
        var key = new byte[16];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + 1);
        }

        return key;
    }

    private static JsonElement Tree(params string[] nodes) =>
        Parse("{\"a\":\"t\",\"t\":{\"f\":[" + string.Join(",", nodes) + "]}}");

    private static string FileNode(byte[] masterKey, string handle, string parent, string name, long size)
    {
        var nodeKey = new byte[32];
        for (var i = 0; i < nodeKey.Length; i++)
        {
            nodeKey[i] = (byte)(i + 9);
        }

        var attributes = MegaCodec.ToBase64(MegaCrypto.EncryptAttributes(name, MegaCrypto.AttributeKey(nodeKey, folder: false)));
        var key = MegaCodec.ToBase64(MegaCrypto.AesEcbCrypt(nodeKey, masterKey, encrypt: true));
        return "{\"h\":\"" + handle + "\",\"p\":\"" + parent + "\",\"t\":0,\"s\":" + size + ",\"a\":\"" + attributes + "\",\"k\":\"" + key + "\"}";
    }

    [Fact]
    public void FolderCreateRequestCarriesANodeHandle()
    {
        var request = MegaClient.FolderPutRequest("ParentHd", "attr", "key");
        Assert.Equal("p", request["a"]!.GetValue<string>());
        Assert.Equal("ParentHd", request["t"]!.GetValue<string>());
        Assert.False(request.ContainsKey("v"));
        var node = (JsonObject)request["n"]![0]!;
        Assert.Equal("xxxxxxxx", node["h"]!.GetValue<string>());
        Assert.Equal(1, node["t"]!.GetValue<int>());
        Assert.Equal("attr", node["a"]!.GetValue<string>());
        Assert.Equal("key", node["k"]!.GetValue<string>());
    }

    [Fact]
    public void WindowsNamesStayLegal()
    {
        Assert.Equal("notes.txt", WindowsName.Encode("notes.txt"));
        Assert.Equal("report\uFF1Afinal.txt", WindowsName.Encode("report:final.txt"));
        Assert.EndsWith("\u200B", WindowsName.Encode("CON"));
        Assert.EndsWith("\u200B", WindowsName.Encode("CON.txt"));
        Assert.EndsWith("\u200B", WindowsName.Encode("notes "));
        Assert.DoesNotContain(':', WindowsName.Encode("a/b:c*d"));
        Assert.DoesNotContain('/', WindowsName.Encode("a/b:c*d"));
    }
}
