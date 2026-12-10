using System.Net;
using NextShare.HuaweiShare;

[TestClass]
public sealed class HuaweiAnnouncedAddressTests
{
    /// <summary>
    /// 手机自报的地址与 TCP 来源对不上，是真实网络里的常态（双网卡、热点 NAT、IPv4 映射）。
    /// 这些检查只作旁证：不一致时应当允许传输继续，而不是整批失败。
    /// </summary>
    [TestMethod]
    public void AgreesOnIdenticalAddress()
    {
        Assert.IsTrue(HuaweiDfileSession.AnnouncedAddressMatches(
            IPAddress.Parse("192.168.0.101"), "192.168.0.101"));
    }

    [TestMethod]
    public void AgreesOnIpv4MappedAddress()
    {
        Assert.IsTrue(HuaweiDfileSession.AnnouncedAddressMatches(
            IPAddress.Parse("192.168.0.101"), "::ffff:192.168.0.101"));
    }

    [TestMethod]
    public void DisagreesOnDifferentAddress()
    {
        // 手机在热点下自报 10.0.0.5，而它在局域网里实际是 192.168.0.101。
        Assert.IsFalse(HuaweiDfileSession.AnnouncedAddressMatches(
            IPAddress.Parse("192.168.0.101"), "10.0.0.5"));
    }

    [TestMethod]
    public void DisagreesOnMissingOrMalformedAddress()
    {
        Assert.IsFalse(HuaweiDfileSession.AnnouncedAddressMatches(IPAddress.Parse("192.168.0.101"), null));
        Assert.IsFalse(HuaweiDfileSession.AnnouncedAddressMatches(IPAddress.Parse("192.168.0.101"), ""));
        Assert.IsFalse(HuaweiDfileSession.AnnouncedAddressMatches(IPAddress.Parse("192.168.0.101"), "not-an-ip"));
        Assert.IsFalse(HuaweiDfileSession.AnnouncedAddressMatches(null, "192.168.0.101"));
    }
}
