using System.Text.Json;
using NextShare.Core.Networking;
using NextShare.Core.Protocol;

[TestClass]
public sealed class ClipboardTextTests
{
    [TestMethod]
    public void UnicodeTextRoundTripsThroughProtocolPayload()
    {
        const string text = "NextShare 文本：你好，鸿蒙。\nSecond line 🌐";

        var payload = ClipboardText.Encode(text);
        var message = ProtocolCodec.Decode(ProtocolCodec.Encode("clipboard", "session", 1, payload));

        Assert.AreEqual(text, ClipboardText.Decode(message.Payload));
    }

    [TestMethod]
    public void OversizedTextIsRejectedBeforeSending()
    {
        string text = new('x', ClipboardText.MaxUtf8Bytes + 1);

        Assert.ThrowsExactly<ArgumentException>(() => ClipboardText.Encode(text));
        string oversizedBase64 = Convert.ToBase64String(new byte[ClipboardText.MaxUtf8Bytes + 1]);
        using var document = JsonDocument.Parse($"{{\"data\":\"{oversizedBase64}\"}}");
        Assert.ThrowsExactly<FormatException>(() => ClipboardText.Decode(document.RootElement));
    }
}
