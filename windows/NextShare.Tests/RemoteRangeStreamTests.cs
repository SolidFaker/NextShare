using NextShare.Core.Networking;

[TestClass]
public sealed class RemoteRangeStreamTests
{
    private static byte[] Payload(int length)
    {
        return [.. Enumerable.Range(0, length).Select(value => (byte)(value % 251))];
    }

    private static RemoteRangeStream Create(byte[] payload, List<(long Offset, int Length)> requests)
    {
        return new RemoteRangeStream(payload.Length, (offset, length) =>
        {
            requests.Add((offset, length));
            int available = (int)Math.Max(0, Math.Min(length, payload.Length - offset));
            if (available == 0)
            {
                return Task.FromResult(ReadOnlyMemory<byte>.Empty);
            }

            byte[] slice = new byte[available];
            Array.Copy(payload, offset, slice, 0, available);
            return Task.FromResult<ReadOnlyMemory<byte>>(slice);
        });
    }

    [TestMethod]
    public void ReadsWholeFileAcrossManyBlocks()
    {
        byte[] payload = Payload(RemoteRangeStream.ChunkBytes * 5 + 1234);
        var requests = new List<(long Offset, int Length)>();

        using var stream = Create(payload, requests);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        CollectionAssert.AreEqual(payload, copy.ToArray());
    }

    [TestMethod]
    public void EachRequestIsCappedToOneChunk()
    {
        byte[] payload = Payload(1024 * 1024);
        var requests = new List<(long Offset, int Length)>();

        using var stream = Create(payload, requests);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        Assert.IsGreaterThan(1, requests.Count, "应该分多次请求，而不是一次拉完");
        foreach ((long _, int length) in requests)
        {
            Assert.IsLessThanOrEqualTo(RemoteRangeStream.ChunkBytes, length);
        }
    }

    [TestMethod]
    public void OnlyPrefetchesBoundedWindow()
    {
        byte[] payload = Payload(RemoteRangeStream.ChunkBytes * 50);
        var requests = new List<(long Offset, int Length)>();

        using var stream = Create(payload, requests);
        // 只读一个字节：内存里最多只应有 pipeline 深度那么多在途/已缓存块，
        // 不应把整个文件拉下来。
        int read = stream.Read(new byte[1], 0, 1);

        Assert.AreEqual(1, read);
        // 自适应窗口在时延很低时会放大，允许到上界多一两个；
        // 关键是远小于"把整个文件拉下来"所需的 50 个块。
        Assert.IsLessThanOrEqualTo(RemoteRangeStream.MaxWindow + 2, requests.Count);
    }

    [TestMethod]
    public void EmptyResponseIsEndOfStream()
    {
        var stream = new RemoteRangeStream(100, (_, _) => Task.FromResult(ReadOnlyMemory<byte>.Empty));
        byte[] buffer = new byte[16];

        Assert.AreEqual(0, stream.Read(buffer, 0, buffer.Length));
    }

    /// <summary>
    /// 资源管理器的粘贴引擎会先问长度、再可能要回到开头。若定位只改游标不改数据源，
    /// 回退之后读到的就是"接着往下"的内容——文件内容会整体错位，而且看不出错。
    /// </summary>
    [TestMethod]
    public void SeekBackToStartRereadsTheSameBytes()
    {
        byte[] payload = Payload(RemoteRangeStream.ChunkBytes * 3);
        var requests = new List<(long Offset, int Length)>();

        using var stream = Create(payload, requests);
        byte[] first = new byte[4096];
        int got = stream.Read(first, 0, first.Length);
        Assert.AreEqual(first.Length, got);

        Assert.AreEqual(0L, stream.Seek(0, SeekOrigin.Begin));
        byte[] again = new byte[4096];
        got = stream.Read(again, 0, again.Length);

        Assert.AreEqual(again.Length, got);
        CollectionAssert.AreEqual(first, again);
    }

    [TestMethod]
    public void SeekPastEndOfStreamReturnsNothing()
    {
        byte[] payload = Payload(4096);
        var stream = Create(payload, []);

        Assert.AreEqual(payload.Length, stream.Seek(0, SeekOrigin.End));
        Assert.AreEqual(0, stream.Read(new byte[16], 0, 16));
    }

    [TestMethod]
    public void SeekBeforeStartIsRejected()
    {
        var stream = Create(Payload(4096), []);

        Assert.ThrowsExactly<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
    }
}
