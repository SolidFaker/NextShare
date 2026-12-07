using System.Text;
using System.Text.Json;
using NextShare.HuaweiShare;

[TestClass]
public sealed class HuaweiDiscoveryTests
{
    private static HuaweiIdentity CreateIdentity()
    {
        string directory = Path.Combine(Path.GetTempPath(), "NextShareTests", Guid.NewGuid().ToString("N"));
        return HuaweiIdentity.Load(directory);
    }

    /// <summary>
    /// 应答里 mode 必须是 10。写成 1（发现者）时手机不会报错，只是永远不把电脑列出来——
    /// 这正是之前卡了很久的原因，所以钉死它。
    /// </summary>
    [TestMethod]
    public void AdvertisementDeclaresReceiverNotDiscoverer()
    {
        using HuaweiIdentity identity = CreateIdentity();
        byte[] frame = HuaweiDiscovery.BuildAdvertisement(identity, "192.168.0.106", 38790, "ENBIN-PC", 7);

        CollectionAssert.AreEqual(new byte[] { 0x40, 0x02, 0x00, 0x07 }, frame[..4].ToArray());
        JsonElement root = ParsePayload(frame);
        Assert.AreEqual(10, root.GetProperty("mode").GetInt32());
        Assert.AreEqual(12, root.GetProperty("type").GetInt32());
        Assert.AreEqual(5, root.GetProperty("bType").GetInt32());
        Assert.AreEqual("port:38790,", root.GetProperty("serviceData").GetString());
        Assert.IsFalse(root.TryGetProperty("coapUri", out _), "单播应答不能带 coapUri");
    }

    [TestMethod]
    public void AdvertisementAdvertisesShareCapabilityOnly()
    {
        using HuaweiIdentity identity = CreateIdentity();
        JsonElement root = ParsePayload(HuaweiDiscovery.BuildAdvertisement(
            identity, "192.168.0.106", 38790, "ENBIN-PC", 1));

        int[] capabilities = root.GetProperty("capabilityBitmap")
            .EnumerateArray().Select(item => item.GetInt32()).ToArray();
        CollectionAssert.AreEqual(new[] { 256 }, capabilities, "只宣告 SHARE 位");
        Assert.AreEqual(identity.DeviceId, JsonDocument.Parse(
            root.GetProperty("deviceId").GetString()!).RootElement.GetProperty("UDID").GetString());
    }

    [TestMethod]
    public void ParsesPhoneBroadcast()
    {
        byte[] datagram = BuildPhoneBroadcast("192.168.0.101", 43583, "Mate 80 Pro Max");

        Assert.IsTrue(HuaweiDiscovery.TryParseBroadcast(datagram, out HuaweiBroadcast? broadcast));
        Assert.IsNotNull(broadcast);
        Assert.AreEqual(43583, broadcast.SessionPort);
        Assert.AreEqual("Mate 80 Pro Max", broadcast.Name);
        Assert.IsFalse(broadcast.Confirmable, "手机广播是 NON 报文");
    }

    [TestMethod]
    public void IgnoresOtherBusinessTypes()
    {
        // 5684 上还有别的软总线业务；只有 bType=5（分享）才是给我们看的。
        byte[] datagram = BuildPhoneBroadcast("192.168.0.101", 43583, "别的设备", businessType: 2);

        Assert.IsFalse(HuaweiDiscovery.TryParseBroadcast(datagram, out _));
    }

    [TestMethod]
    public void RejectsNonCoapGarbage()
    {
        Assert.IsFalse(HuaweiDiscovery.TryParseBroadcast(new byte[] { 1, 2, 3, 4 }, out _));
        Assert.IsFalse(HuaweiDiscovery.TryParseBroadcast([], out _));
    }

    private static JsonElement ParsePayload(byte[] datagram)
    {
        int start = Array.IndexOf(datagram, (byte)0xFF) + 1;
        int end = datagram.Length;
        while (end > start && datagram[end - 1] == 0)
        {
            end--;
        }

        return JsonDocument.Parse(Encoding.UTF8.GetString(datagram, start, end - start)).RootElement.Clone();
    }

    private static byte[] BuildPhoneBroadcast(string localIp, int sessionPort, string name, int businessType = 5)
    {
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["deviceId"] = "{\"UDID\":\"C438F8E4C2AC94B7\"}",
            ["devicename"] = name,
            ["type"] = 14,
            ["mode"] = 1,
            ["deviceHash"] = "80086000304643395",
            ["serviceData"] = $"port:{sessionPort},",
            ["extendServiceData"] = "nbVer:9,OH:1,abl:31,rssi:-56",
            ["wlanIp"] = localIp,
            ["capabilityBitmap"] = new[] { 448 },
            ["bType"] = businessType,
            ["bData"] = "allCap:320",
            ["seqNo"] = 1,
            ["coapUri"] = $"coap://{localIp}/device_discover"
        });

        var body = new List<byte> { 0x50, 0x02, 0x12, 0x34 };
        byte[] host = Encoding.UTF8.GetBytes(localIp);
        body.Add((byte)((3 << 4) | 13));
        body.Add((byte)(host.Length - 13));
        body.AddRange(host);
        body.Add((byte)((8 << 4) | 13));
        body.Add((byte)(15 - 13));
        body.AddRange(Encoding.UTF8.GetBytes("device_discover"));
        body.Add(0xFF);
        body.AddRange(Encoding.UTF8.GetBytes(json));
        body.Add(0x00);
        return [.. body];
    }
}
