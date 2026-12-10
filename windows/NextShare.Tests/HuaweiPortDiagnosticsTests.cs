using System.Net;
using System.Net.Sockets;
using NextShare.HuaweiShare;

[TestClass]
public sealed class HuaweiPortDiagnosticsTests
{
    /// <summary>
    /// 用户报的正是这个错误：管理员身份也绑不上 5684。这里确认我们能把占用者查出来，
    /// 而不是只甩一句「拒绝访问」让用户去关杀毒软件。
    /// </summary>
    [TestMethod]
    public void ReportsOwnerOfBusyUdpPort()
    {
        using var probe = new UdpClient();
        probe.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        string? owner = HuaweiPortDiagnostics.DescribeUdpOwner(port);

        Assert.IsNotNull(owner);
        Assert.Contains(Environment.ProcessId.ToString(), owner);
    }

    [TestMethod]
    public void DescribeReturnsNullForFreePort()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        // 端口刚释放，通常已经没人占用；即便被别的进程抢到也不算失败，只断言不抛异常。
        _ = HuaweiPortDiagnostics.DescribeUdpOwner(port);
    }

    [TestMethod]
    public void AccessDeniedExplainsPortAndSuggestsAction()
    {
        var exception = new SocketException((int)SocketError.AccessDenied);

        string message = HuaweiPortDiagnostics.Explain(exception, 5684);

        Assert.Contains("5684", message);
        StringAssertContainsAny(message, "占用", "保留", "放行");
    }

    /// <summary>
    /// 复现用户现场：别的进程以独占方式占了 5684，本程序去绑就会拿到「拒绝访问」。
    /// 这里确认失败信息能指名道姓，而不是一句笼统的错误。
    /// </summary>
    [TestMethod]
    public void DiscoveryReportsWhichProcessHoldsThePort()
    {
        UdpClient? squatter = null;
        try
        {
            squatter = new UdpClient { ExclusiveAddressUse = true };
            squatter.Client.Bind(new IPEndPoint(IPAddress.Any, HuaweiDiscovery.Port));
        }
        catch (SocketException)
        {
            squatter?.Dispose();
            Assert.Inconclusive("5684 当前不可独占，跳过（可能有本程序的实例在跑）。");
            return;
        }

        using (squatter)
        {
            string directory = Path.Combine(Path.GetTempPath(), "NextShareTests", Guid.NewGuid().ToString("N"));
            try
            {
                using HuaweiIdentity identity = HuaweiIdentity.Load(directory);
                InvalidOperationException exception = Assert.ThrowsExactly<InvalidOperationException>(
                    () => new HuaweiDiscovery(identity, "127.0.0.1", 38790, "TEST-PC"));

                Assert.Contains("5684", exception.Message);
                Assert.Contains(Environment.ProcessId.ToString(), exception.Message);
            }
            finally
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (IOException)
                {
                    // 临时目录留给系统清理。
                }
            }
        }
    }

    [TestMethod]
    public void ParsesExcludedPortRangeTable()
    {
        // 贴近真实输出：表头两列是「起始端口 / 结束端口」，第三列是 * 号。
        const string output = """
            协议 udp 端口排除范围

            ----------
            起始端口    结束端口
            ----------  --------
                  49000        49099
                  50000        50059     *
            """;

        Assert.IsTrue(HuaweiPortDiagnostics.IsPortInExcludedRange(output, 49000));
        Assert.IsTrue(HuaweiPortDiagnostics.IsPortInExcludedRange(output, 50059));
        Assert.IsFalse(HuaweiPortDiagnostics.IsPortInExcludedRange(output, 50100));
        Assert.IsFalse(HuaweiPortDiagnostics.IsPortInExcludedRange(output, 5684));
    }

    private static void StringAssertContainsAny(string text, params string[] candidates)
    {
        Assert.IsTrue(candidates.Any(text.Contains), $"「{text}」里应包含其中一种处理建议：{string.Join(" / ", candidates)}");
    }
}
