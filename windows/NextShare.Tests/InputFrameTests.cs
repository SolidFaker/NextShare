using NextShare.Core.Protocol;

[TestClass]
public sealed class InputFrameTests
{
    [TestMethod]
    public void KeyFrameCarriesIdSilentFlagAndCode()
    {
        byte[] frame = ProtocolCodec.EncodeKeyInput(0x01020304, silent: false, 0x3A3B, 2);

        Assert.AreEqual(ProtocolCodec.InputFrameMarker, frame[0]);
        Assert.AreEqual(ProtocolCodec.InputKind.Key, frame[1]);
        Assert.AreEqual(0x01020304u,
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(2)));
        Assert.AreEqual((byte)0, frame[6]);
        Assert.AreEqual(0x3A3Bu,
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(7)));
        Assert.AreEqual((byte)2, frame[9]);
    }

    [TestMethod]
    public void MouseMoveFrameKeepsSignedDeltas()
    {
        byte[] frame = ProtocolCodec.EncodeMouseMoveInput(7, silent: true, -12, 34);

        Assert.AreEqual(ProtocolCodec.InputKind.MouseMove, frame[1]);
        Assert.AreEqual((byte)1, frame[6]);
        Assert.AreEqual(-12, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(7)));
        Assert.AreEqual(34, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(11)));
    }

    [TestMethod]
    public void ButtonAndWheelFramesAreDistinct()
    {
        byte[] button = ProtocolCodec.EncodeMouseButtonInput(1, false, 3, 1);
        byte[] wheel = ProtocolCodec.EncodeMouseWheelInput(1, false, 0, -120);

        Assert.AreEqual(ProtocolCodec.InputKind.MouseButton, button[1]);
        Assert.AreEqual(ProtocolCodec.InputKind.MouseWheel, wheel[1]);
        Assert.AreNotEqual(button.Length, wheel.Length);
        Assert.AreEqual(-120,
            System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(wheel.AsSpan(11)));
    }

    [TestMethod]
    public void InputFramesAreNotMistakenForFileChunks()
    {
        byte[] frame = ProtocolCodec.EncodeKeyInput(1, false, 4, 1);

        Assert.AreEqual(ProtocolCodec.InputFrameMarker, frame[0]);
        Assert.AreNotEqual(ProtocolCodec.BinaryFrameMarker, frame[0]);
        Assert.IsFalse(ProtocolCodec.TryDecodeBinaryChunk(frame, out _));
    }
}
