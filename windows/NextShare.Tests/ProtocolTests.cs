using System.Text;
using NextShare.Core.Protocol;

namespace NextShare.Tests;

[TestClass]
public sealed class ProtocolTests
{
    [TestMethod]
    public async Task FrameRoundTripPreservesMessage()
    {
        byte[] payload = ProtocolCodec.Encode(ProtocolMessageTypes.Synthetic, "session-a", 7,
            new { probeId = 42, dx = 0, dy = 0 });
        using var stream = new MemoryStream();
        await ProtocolCodec.WriteFrameAsync(stream, payload, CancellationToken.None);
        stream.Position = 0;

        ProtocolMessage message = await ProtocolCodec.ReadFrameAsync(stream, CancellationToken.None);

        Assert.AreEqual(ProtocolCodec.CurrentVersion, message.Version);
        Assert.AreEqual(ProtocolMessageTypes.Synthetic, message.Type);
        Assert.AreEqual("session-a", message.Session);
        Assert.AreEqual(7u, message.Sequence);
        Assert.AreEqual(42, message.Payload.GetProperty("probeId").GetInt32());
    }

    [TestMethod]
    public async Task FragmentedFrameIsReassembled()
    {
        byte[] payload = ProtocolCodec.Encode(ProtocolMessageTypes.Ping, "session-b", 1,
            new { sentAt = 123456789 });
        using var stream = new ChunkedReadStream();
        await ProtocolCodec.WriteFrameAsync(stream, payload, CancellationToken.None);
        stream.Position = 0;

        ProtocolMessage message = await ProtocolCodec.ReadFrameAsync(stream, CancellationToken.None);

        Assert.AreEqual(123456789, message.Payload.GetProperty("sentAt").GetInt32());
    }

    [TestMethod]
    public async Task OversizedFrameIsRejected()
    {
        int oversize = ProtocolCodec.MaxPayloadBytes + 1;
        byte[] header =
        [
            (byte)(oversize >> 24), (byte)(oversize >> 16), (byte)(oversize >> 8), (byte)oversize
        ];
        using var stream = new MemoryStream(header);

        await Assert.ThrowsExactlyAsync<ProtocolException>(() =>
            ProtocolCodec.ReadFrameAsync(stream, CancellationToken.None));
    }

    [TestMethod]
    public void InvalidJsonIsRejected()
    {
        Assert.ThrowsExactly<ProtocolException>(() => ProtocolCodec.Decode("{not-json}"u8.ToArray()));
    }

    [TestMethod]
    public void UnsupportedVersionIsRejected()
    {
        byte[] payload = ProtocolCodec.Encode(ProtocolMessageTypes.Ping, "session-c", 1, new { });
        string json = Encoding.UTF8.GetString(payload)
            .Replace($"\"v\":{ProtocolCodec.CurrentVersion}", $"\"v\":{ProtocolCodec.CurrentVersion + 1}");

        ProtocolException exception = Assert.ThrowsExactly<ProtocolException>(() =>
            ProtocolCodec.Decode(Encoding.UTF8.GetBytes(json)));
        Assert.AreEqual("unsupported_version", exception.Code);
    }

    [TestMethod]
    public void ZeroSequenceIsRejected()
    {
        byte[] payload = ProtocolCodec.Encode(ProtocolMessageTypes.Ping, "session-d", 1, new { });
        string json = Encoding.UTF8.GetString(payload).Replace("\"seq\":1", "\"seq\":0");

        ProtocolException exception = Assert.ThrowsExactly<ProtocolException>(() =>
            ProtocolCodec.Decode(Encoding.UTF8.GetBytes(json)));
        Assert.AreEqual("invalid_sequence", exception.Code);
    }

    private sealed class ChunkedReadStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            return base.Read(buffer, offset, Math.Min(count, 3));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
        }
    }
}
