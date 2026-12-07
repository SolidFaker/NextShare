using NextShare.HuaweiShare;

[TestClass]
public sealed class HuaweiProtocolTests
{
    [TestMethod]
    public void VarintRoundTripsBoundaryValues()
    {
        // 这些是编码切换位数的边界：127 是单字节上限，128 起进两字节。
        foreach (int value in new[] { 0, 1, 127, 128, 255, 300, 16383, 16384, 65535 })
        {
            var buffer = new List<byte>();
            HuaweiProtocol.WriteVarint(buffer, value);
            int offset = 0;
            Assert.AreEqual(value, HuaweiProtocol.ReadVarint(buffer.ToArray(), ref offset), $"值 {value}");
            Assert.AreEqual(buffer.Count, offset, $"值 {value} 应正好读完");
        }
    }

    [TestMethod]
    public void VarintUsesFinalByteFlag()
    {
        // 「最高位标记最后一字节」——和 protobuf 的续位语义相反，写错会让整包错位且不报错。
        var single = new List<byte>();
        HuaweiProtocol.WriteVarint(single, 1);
        CollectionAssert.AreEqual(new byte[] { 0x81 }, single.ToArray());

        var doubleByte = new List<byte>();
        HuaweiProtocol.WriteVarint(doubleByte, 300);
        CollectionAssert.AreEqual(new byte[] { 0x2C, 0x82 }, doubleByte.ToArray());
    }

    [TestMethod]
    public void TruncatedVarintIsRejected()
    {
        byte[] data = [0x2C];
        Assert.ThrowsExactly<FormatException>(() =>
        {
            int offset = 0;
            int value = HuaweiProtocol.ReadVarint(data, ref offset);
            _ = value;
        });
    }

    [TestMethod]
    public void TlvRoundTrips()
    {
        byte[] encoded = HuaweiProtocol.Tlv(6, [1, 2, 3, 4]);
        ReadOnlySpan<byte> value = HuaweiProtocol.UnwrapTlv(encoded, 6);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, value.ToArray());
    }

    [TestMethod]
    public void WrongTlvTagIsRejected()
    {
        byte[] encoded = HuaweiProtocol.Tlv(6, [1, 2, 3]);

        Assert.ThrowsExactly<FormatException>(() =>
        {
            ReadOnlySpan<byte> value = HuaweiProtocol.UnwrapTlv(encoded, 3);
            _ = value;
        });
    }

    [TestMethod]
    public void FrameRoundTripsThroughStream()
    {
        byte[] payload = [.. Enumerable.Range(0, 500).Select(value => (byte)value)];
        byte[] encoded = HuaweiProtocol.BuildFrame(HuaweiProtocol.ModuleEnvelope, 42, HuaweiProtocol.CommandResponse, payload);

        using var stream = new MemoryStream(encoded);
        HuaweiProtocol.Frame? frame = HuaweiProtocol.ReadFrame(stream, TimeSpan.FromSeconds(1));

        Assert.IsNotNull(frame);
        Assert.AreEqual(HuaweiProtocol.ModuleEnvelope, frame.Module);
        Assert.AreEqual(42UL, frame.Sequence);
        Assert.AreEqual(HuaweiProtocol.CommandResponse, frame.Command);
        CollectionAssert.AreEqual(payload, frame.Payload);
    }

    [TestMethod]
    public void FrameHeaderIsTwentyFourBytesLittleEndian()
    {
        byte[] encoded = HuaweiProtocol.BuildFrame(HuaweiProtocol.ModuleJson, 0, 0, [0x7B, 0x7D, 0x00]);

        Assert.HasCount(27, encoded);
        CollectionAssert.AreEqual(new byte[] { 0xCE, 0xFA, 0xBE, 0xBA }, encoded[..4].ToArray());
        Assert.AreEqual(8, BitConverter.ToInt32(encoded, 4));
        Assert.AreEqual(0, BitConverter.ToInt32(encoded, 16));
        Assert.AreEqual(3, BitConverter.ToInt32(encoded, 20));
    }

    [TestMethod]
    public void BadMagicIsRejected()
    {
        byte[] encoded = HuaweiProtocol.BuildFrame(HuaweiProtocol.ModuleJson, 0, 0, []);
        encoded[0] = 0x00;
        using var stream = new MemoryStream(encoded);

        Assert.ThrowsExactly<InvalidDataException>(() => HuaweiProtocol.ReadFrame(stream, TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public void EnvelopeRoundTripsInPlaintext()
    {
        byte[] fingerprint = "0123456789ABCDEF"u8.ToArray();
        byte[] body = HuaweiProtocol.Tlv(3, HuaweiProtocol.Tlv(1, []));

        byte[] encoded = HuaweiProtocol.BuildEnvelope(fingerprint, HuaweiProtocol.SecurityPlaintext, [], body);
        HuaweiProtocol.Envelope envelope = HuaweiProtocol.ParseEnvelope(encoded, out ReadOnlySpan<byte> metadata);

        CollectionAssert.AreEqual(fingerprint, envelope.Fingerprint);
        Assert.AreEqual(HuaweiProtocol.SecurityPlaintext, envelope.SecurityMode);
        Assert.IsEmpty(metadata.ToArray());
        CollectionAssert.AreEqual(body, envelope.Body);
    }

    [TestMethod]
    public void EnvelopeKeepsMetadataSeparate()
    {
        byte[] fingerprint = "FFE3F57F7D04655E"u8.ToArray();
        byte[] metadata = HuaweiProtocol.Tlv(1, new byte[16]);
        byte[] body = [1, 2, 3];

        byte[] encoded = HuaweiProtocol.BuildEnvelope(fingerprint, HuaweiProtocol.SecurityAes, metadata, body);
        HuaweiProtocol.Envelope envelope = HuaweiProtocol.ParseEnvelope(encoded, out ReadOnlySpan<byte> parsed);

        Assert.AreEqual(HuaweiProtocol.SecurityAes, envelope.SecurityMode);
        CollectionAssert.AreEqual(metadata, parsed.ToArray());
        CollectionAssert.AreEqual(body, envelope.Body);
    }

    [TestMethod]
    public void JsonPayloadTrimsTrailingNul()
    {
        byte[] payload = HuaweiProtocol.EncodeJsonPayload("{\"CODE\":4}");

        Assert.HasCount(11, payload);
        Assert.AreEqual("{\"CODE\":4}", HuaweiProtocol.DecodeJsonPayload(payload));
    }
}
