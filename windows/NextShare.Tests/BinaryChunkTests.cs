using NextShare.Core.Protocol;

[TestClass]
public sealed class BinaryChunkTests
{
    [TestMethod]
    public void RoundTripsHeaderAndData()
    {
        byte[] data = [9, 8, 7, 6, 5];

        byte[] frame = ProtocolCodec.EncodeBinaryChunk(0x01020304, 7, 0x0000000100000002, data);

        Assert.HasCount(ProtocolCodec.BinaryHeaderBytes + data.Length, frame);
        Assert.IsTrue(ProtocolCodec.TryDecodeBinaryChunk(frame, out BinaryChunk? chunk));
        Assert.IsNotNull(chunk);
        Assert.AreEqual(0x01020304u, chunk!.TransferId);
        Assert.AreEqual(7, chunk.FileIndex);
        Assert.AreEqual(0x0000000100000002L, chunk.Offset);
        CollectionAssert.AreEqual(data, chunk.Data.ToArray());
    }

    [TestMethod]
    public void JsonPayloadIsNotMistakenForBinary()
    {
        byte[] json = "{\"type\":\"ping\"}"u8.ToArray();

        Assert.IsFalse(ProtocolCodec.TryDecodeBinaryChunk(json, out _));
    }

    [TestMethod]
    public void TruncatedFrameIsRejected()
    {
        Assert.IsFalse(ProtocolCodec.TryDecodeBinaryChunk([0x00, 0x01], out _));
    }

    [TestMethod]
    public void FullSizeChunkFitsInFrameLimit()
    {
        // 二进制分块要能装下按块大小满规格的数据，否则大文件会退化成小块。
        int chunkBytes = NextShare.Core.Networking.RemoteRangeStream.ChunkBytes;
        byte[] frame = ProtocolCodec.EncodeBinaryChunk(1, 0, 0, new byte[chunkBytes]);

        Assert.IsLessThanOrEqualTo(ProtocolCodec.MaxPayloadBytes, frame.Length);
    }
}
