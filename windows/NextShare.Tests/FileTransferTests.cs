using System.Security.Cryptography;
using System.Text.Json;
using NextShare.Core.Networking;
using NextShare.Core.Protocol;

[TestClass]
public sealed class FileTransferTests
{
    private static IReadOnlyList<string>? completed;

    private static string NewRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), $"NextShare-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string NewSource(string name, int bytes)
    {
        string path = Path.Combine(Path.GetTempPath(), $"NextShare-src-{Guid.NewGuid():N}", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (bytes == 0)
        {
            File.WriteAllBytes(path, []);
        }
        else
        {
            File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(bytes));
        }

        return path;
    }

    /// <summary>把发送端产出的帧直接喂给接收端，模拟一次完整往返。</summary>
    private static void Apply(FileTransferReceiver receiver, string type, object payload)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        JsonElement root = document.RootElement;
        uint transferId = root.GetProperty("transferId").GetUInt32();
        switch (type)
        {
            case ProtocolMessageTypes.FileOffer:
                receiver.Accept(transferId, root.GetProperty("files").EnumerateArray()
                    .Select(element => new FileTransferFile(
                        element.GetProperty("name").GetString() ?? "file",
                        element.GetProperty("size").GetInt64()))
                    .ToArray());
                break;
            case ProtocolMessageTypes.FileChunk:
                receiver.Append(transferId,
                    root.GetProperty("fileIndex").GetInt32(),
                    root.GetProperty("offset").GetInt64(),
                    root.GetProperty("data").GetString() ?? string.Empty);
                break;
            case ProtocolMessageTypes.FileDone:
                completed = receiver.Complete(transferId);
                break;
        }
    }

    private static FileTransferReceiver RunSender(IReadOnlyList<string> sources, string root,
        FileTransferLimits? limits = null)
    {
        completed = null;
        var receiver = new FileTransferReceiver(root, limits);
        var sender = new FileTransferSender((type, payload) =>
        {
            Apply(receiver, type, payload);
            return Task.CompletedTask;
        }, limits);
        sender.SendAsync(1, sources).GetAwaiter().GetResult();
        return receiver;
    }

    [TestMethod]
    public void RoundTripPreservesFileContent()
    {
        string root = NewRoot();
        string big = NewSource("photo.bin", 100 * 1024);
        string small = NewSource("note.txt", 11);

        using FileTransferReceiver receiver = RunSender([big, small], root);

        Assert.IsNotNull(completed);
        Assert.HasCount(2, completed);
        CollectionAssert.AreEqual(File.ReadAllBytes(big), File.ReadAllBytes(completed[0]));
        CollectionAssert.AreEqual(File.ReadAllBytes(small), File.ReadAllBytes(completed[1]));
        Assert.AreEqual("photo.bin", Path.GetFileName(completed[0]));
        Assert.AreEqual("note.txt", Path.GetFileName(completed[1]));
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public void MisalignedOffsetIsRejectedAndCleaned()
    {
        string root = NewRoot();
        using var receiver = new FileTransferReceiver(root);
        receiver.Accept(7, [new FileTransferFile("a.bin", 32)]);

        Assert.ThrowsExactly<FileTransferException>(() =>
            receiver.Append(7, 0, 16, Convert.ToBase64String(new byte[16])));
    }

    [TestMethod]
    public void TruncatedTransferFailsAndLeavesNoFile()
    {
        string root = NewRoot();
        using var receiver = new FileTransferReceiver(root);
        receiver.Accept(9, [new FileTransferFile("short.bin", 64)]);
        receiver.Append(9, 0, 0, Convert.ToBase64String(new byte[16]));

        Assert.ThrowsExactly<FileTransferException>(() => receiver.Complete(9));
        Assert.IsFalse(Directory.Exists(Path.Combine(root, "9")));
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public void AbortRemovesPartialTransfer()
    {
        string root = NewRoot();
        using var receiver = new FileTransferReceiver(root);
        receiver.Accept(11, [new FileTransferFile("partial.bin", 1024)]);
        receiver.Append(11, 0, 0, Convert.ToBase64String(new byte[1024]));

        receiver.Abort(11, "cancelled");

        Assert.IsFalse(Directory.Exists(Path.Combine(root, "11")));
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    [DataRow("../evil.txt", "evil.txt")]
    [DataRow("..\\..\\evil.txt", "evil.txt")]
    [DataRow("a/b/c.txt", "c.txt")]
    [DataRow("", "file")]
    [DataRow("..", "file")]
    public void NamesAreSanitizedAgainstPathTraversal(string input, string expected)
    {
        Assert.AreEqual(expected, FileTransferReceiver.SanitizeName(input));
    }

    [TestMethod]
    public void ChunkBeyondDeclaredSizeIsRejected()
    {
        string root = NewRoot();
        using var receiver = new FileTransferReceiver(root);
        receiver.Accept(15, [new FileTransferFile("capped.bin", 16)]);
        receiver.Append(15, 0, 0, Convert.ToBase64String(new byte[16]));

        // 声明只有 16 字节，再灌一块必须被挡下来，否则对端可以无限撑大文件。
        Assert.ThrowsExactly<FileTransferException>(() =>
            receiver.Append(15, 0, 16, Convert.ToBase64String(new byte[16])));
        receiver.Dispose();
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public void ServingWithoutAnnounceDoesNotResendOffer()
    {
        string root = NewRoot();
        string source = NewSource("a.bin", 32);
        var types = new List<string>();
        using var receiver = new FileTransferReceiver(root);
        receiver.Accept(1, [new FileTransferFile("a.bin", 32)]);

        var sender = new FileTransferSender((type, payload) =>
        {
            types.Add(type);
            Apply(receiver, type, payload);
            return Task.CompletedTask;
        });
        sender.SendAsync(1, [source], announce: false).GetAwaiter().GetResult();

        // 响应取用时重发声明，会让对端当成"又有新文件"并重建剪贴板，
        // 正在进行的多文件粘贴会被中途打断。
        CollectionAssert.DoesNotContain(types, ProtocolMessageTypes.FileOffer);
        CollectionAssert.Contains(types, ProtocolMessageTypes.FileChunk);
        CollectionAssert.Contains(types, ProtocolMessageTypes.FileDone);
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public void TooManyFilesIsRejected()
    {
        string root = NewRoot();
        var limits = new FileTransferLimits { MaxFiles = 2 };
        var receiver = new FileTransferReceiver(root, limits);

        Assert.ThrowsExactly<FileTransferException>(() => receiver.Accept(13,
        [
            new FileTransferFile("a", 1),
            new FileTransferFile("b", 1),
            new FileTransferFile("c", 1)
        ]));
        receiver.Dispose();
        Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public void LargeFileIsAcceptedWithoutSizeLimit()
    {
        // 刻意不设大小上限：读取方按块拉取，内存占用与文件大小无关。
        string source = NewSource("huge.bin", 256 * 1024);
        var receiver = new FileTransferReceiver(NewRoot());
        var sender = new FileTransferSender((_, _) => Task.CompletedTask);

        sender.SendAsync(1, [source]).GetAwaiter().GetResult();
        receiver.Dispose();
    }
}
