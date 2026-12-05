using System.Net;
using System.Net.Sockets;
using NextShare.Core.Networking;

[TestClass]
public sealed class DiscoveryTests
{
    [TestMethod]
    public void AdvertisementRoundTripsAndInvalidPacketsAreRejected()
    {
        string requestId = Guid.NewGuid().ToString("N");
        var announcement = new DiscoveryAnnouncement("Windows test", 47653,
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");

        var decoded = DiscoveryProtocol.Decode(DiscoveryProtocol.CreateAdvertisement(requestId, announcement));

        Assert.IsNotNull(decoded);
        Assert.AreEqual("advertisement", decoded.Kind);
        Assert.AreEqual(requestId, decoded.RequestId);
        Assert.AreEqual(announcement, new DiscoveryAnnouncement(decoded.DeviceName, decoded.Port, decoded.Fingerprint));
        Assert.IsNull(DiscoveryProtocol.Decode([]));
        Assert.IsNull(DiscoveryProtocol.Decode("""{"service":"other","version":1,"kind":"query","requestId":"x"}"""u8.ToArray()));
    }

    [TestMethod]
    public async Task UdpServiceCanStopImmediatelyAfterStart()
    {
        var announcement = new DiscoveryAnnouncement("Windows loopback", 47653,
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        var service = new UdpDiscoveryService(() => announcement, 0);
        for (int iteration = 0; iteration < 50; iteration++)
        {
            service.Start();
            await service.StopAsync();
        }
    }

    [TestMethod]
    public async Task UdpQueryReceivesActualAdvertisement()
    {
        var announcement = new DiscoveryAnnouncement("Windows loopback", 47653,
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        var service = new UdpDiscoveryService(() => announcement, 0);
        using var client = new UdpClient(AddressFamily.InterNetwork);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        service.Start();
        try
        {
            byte[] query = DiscoveryProtocol.CreateQuery("loopback-test");
            await client.SendAsync(query, query.Length,
                new IPEndPoint(IPAddress.Loopback, service.Port));
            UdpReceiveResult result = await client.ReceiveAsync(timeout.Token);

            var decoded = DiscoveryProtocol.Decode(result.Buffer);
            Assert.IsNotNull(decoded);
            Assert.AreEqual("advertisement", decoded.Kind);
            Assert.AreEqual("loopback-test", decoded.RequestId);
            Assert.AreEqual(announcement, new DiscoveryAnnouncement(decoded.DeviceName, decoded.Port, decoded.Fingerprint));
        }
        finally
        {
            await service.DisposeAsync();
        }
    }
}
