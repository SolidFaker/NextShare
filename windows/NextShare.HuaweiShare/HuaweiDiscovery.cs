using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace NextShare.HuaweiShare;

/// <summary>一台在同一局域网里、正在广播华为分享的手机。</summary>
public sealed record HuaweiPeer(string Address, string Name, int SessionPort, DateTime LastSeen);

/// <summary>从一条广播报文里解析出来的手机关联信息。</summary>
public sealed record HuaweiBroadcast(string Name, int SessionPort, int MessageId, bool Confirmable);

/// <summary>
/// 华为分享的设备发现。
///
/// 手机每 100 毫秒左右向 5684 端口广播一次 CoAP 请求；接收方要回一条单播广告，
/// 声明自己是「接收方」而不是「发现者」——只有接收方才会出现在分享面板里。
/// 这一步完全明文，不需要证书，也不涉及信任关系。
/// </summary>
public sealed class HuaweiDiscovery : IDisposable
{
    public const int Port = 5684;
    private const string DiscoverUri = "device_discover";

    /// <summary>DSoftBus 能力位里的 SHARE（第 8 位）。</summary>
    private const int ShareCapability = 256;

    /// <summary>DSoftBus 设备类型：电脑。</summary>
    private const int DeviceTypeComputer = 12;

    /// <summary>分享业务（STRATEGY）的业务号。</summary>
    private const int BusinessTypeShare = 5;

    /// <summary>PUBLISH_MODE_PROACTIVE：接收方。写成发现者会让手机静默忽略。</summary>
    private const int ModeReceiver = 10;

    private readonly UdpClient socket;
    private readonly Dictionary<string, HuaweiPeer> peers = [];
    private readonly Dictionary<string, DateTime> lastAdvertised = [];
    private readonly HuaweiIdentity identity;
    private readonly int sessionPort;
    private readonly string displayName;
    private readonly string localAddress;
    private CancellationTokenSource? cancellation;
    private Task? loop;
    private ushort messageId;

    public HuaweiDiscovery(HuaweiIdentity identity, string localAddress, int sessionPort, string displayName)
    {
        this.identity = identity;
        this.localAddress = localAddress;
        this.sessionPort = sessionPort;
        this.displayName = displayName;

        UdpClient opened = new();
        try
        {
            opened.ExclusiveAddressUse = false;
            opened.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            opened.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
            opened.EnableBroadcast = true;
        }
        catch (SocketException exception)
        {
            opened.Dispose();
            // 5684 是固定端口：手机只会往这里发广播，没有替代端口可用，
            // 因此必须把「被谁占了 / 被系统保留」讲清楚，否则用户只会反复试提权。
            throw new InvalidOperationException(HuaweiPortDiagnostics.Explain(exception, Port), exception);
        }

        socket = opened;
    }

    public event Action<HuaweiPeer>? PeerSeen;

    public IReadOnlyList<HuaweiPeer> Peers
    {
        get
        {
            lock (peers)
            {
                return [.. peers.Values];
            }
        }
    }

    public void Start()
    {
        cancellation = new CancellationTokenSource();
        loop = Task.Run(() => RunAsync(cancellation.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                received = await socket.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                continue;
            }
            catch (SocketException)
            {
                continue;
            }

            try
            {
                Handle(received.Buffer, received.RemoteEndPoint);
            }
            catch (Exception)
            {
                // 局域网里任何设备都可能发来奇怪的数据，单条解析失败不该影响监听。
            }
        }
    }

    private void Handle(byte[] datagram, IPEndPoint remote)
    {
        if (!TryParseBroadcast(datagram, out HuaweiBroadcast? broadcast) || broadcast is null)
        {
            return;
        }

        string address = remote.Address.ToString();
        var peer = new HuaweiPeer(address, broadcast.Name, broadcast.SessionPort, DateTime.UtcNow);
        bool isNew;
        lock (peers)
        {
            isNew = !peers.TryGetValue(address, out HuaweiPeer? previous) ||
                previous.SessionPort != peer.SessionPort;
            peers[address] = peer;
        }

        if (isNew)
        {
            PeerSeen?.Invoke(peer);
        }

        // CON 报文要回一条空 ACK（消息层约定，与业务无关）。
        if (broadcast.Confirmable)
        {
            byte[] ack = [0x60, 0x00, (byte)(broadcast.MessageId >> 8), (byte)(broadcast.MessageId & 0xFF)];
            socket.Send(ack, ack.Length, new IPEndPoint(remote.Address, Port));
        }

        // 每台手机最多两秒回一次：手机每 100 毫秒问一次，逐条回答只会白占链路。
        lock (lastAdvertised)
        {
            if (lastAdvertised.TryGetValue(address, out DateTime previous) &&
                (DateTime.UtcNow - previous).TotalMilliseconds < 2000)
            {
                return;
            }

            lastAdvertised[address] = DateTime.UtcNow;
        }

        byte[] advertisement = BuildAdvertisement(identity, localAddress, sessionPort, displayName, ++messageId);
        socket.Send(advertisement, advertisement.Length, new IPEndPoint(remote.Address, Port));
    }

    /// <summary>
    /// 解析手机的广播请求。只认「POST /device_discover 且业务号为分享」的报文——
    /// 同一个 5684 端口上还跑着别的软总线业务，不筛会答错对象。
    /// </summary>
    public static bool TryParseBroadcast(ReadOnlySpan<byte> datagram, out HuaweiBroadcast? broadcast)
    {
        broadcast = null;
        if (datagram.Length < 4 || (datagram[0] >> 6) != 1 || datagram[1] != 0x02)
        {
            return false;
        }

        bool confirmable = ((datagram[0] >> 4) & 0x03) == 0;
        int messageId = (datagram[2] << 8) | datagram[3];
        int offset = 4 + (datagram[0] & 0x0F);
        int running = 0;
        string? path = null;
        while (offset < datagram.Length && datagram[offset] != 0xFF)
        {
            int delta = (datagram[offset] & 0xF0) >> 4;
            int length = datagram[offset] & 0x0F;
            int header = 1;
            if (delta == 13) { delta = datagram[offset + header] + 13; header += 1; }
            else if (delta == 14) { delta = ((datagram[offset + header] << 8) | datagram[offset + header + 1]) + 269; header += 2; }
            if (length == 13) { length = datagram[offset + header] + 13; header += 1; }
            else if (length == 14) { length = ((datagram[offset + header] << 8) | datagram[offset + header + 1]) + 269; header += 2; }
            if (offset + header + length > datagram.Length)
            {
                return false;
            }

            running += delta;
            if (running == 11)
            {
                path = Encoding.UTF8.GetString(datagram.Slice(offset + header, length));
            }

            offset += header + length;
        }

        if (path != DiscoverUri || offset >= datagram.Length || datagram[offset] != 0xFF)
        {
            return false;
        }

        int start = offset + 1;
        int end = datagram.Length;
        while (end > start && datagram[end - 1] == 0)
        {
            end--;
        }

        if (end <= start)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(Encoding.UTF8.GetString(datagram.Slice(start, end - start)));
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("bType", out JsonElement business) || business.GetInt32() != BusinessTypeShare)
            {
                return false;
            }

            if (!root.TryGetProperty("serviceData", out JsonElement service) ||
                !TryParsePort(service.GetString(), out int peerPort))
            {
                return false;
            }

            string name = root.TryGetProperty("devicename", out JsonElement nameElement)
                ? nameElement.GetString() ?? "Huawei"
                : "Huawei";
            broadcast = new HuaweiBroadcast(name, peerPort, messageId, confirmable);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>构造接收方广告。<see cref="HuaweiPeer"/> 的应答位必须与请求相反。</summary>
    public static byte[] BuildAdvertisement(HuaweiIdentity identity, string localAddress, int sessionPort,
        string displayName, ushort messageId)
    {
        var fields = new Dictionary<string, object>
        {
            ["deviceId"] = $"{{\"UDID\":\"{identity.DeviceId}\"}}",
            ["devicename"] = displayName,
            ["type"] = DeviceTypeComputer,
            ["hicomversion"] = string.Empty,
            ["mode"] = ModeReceiver,
            ["deviceHash"] = string.Empty,
            ["serviceData"] = $"port:{sessionPort},",
            ["extendServiceData"] = "osType:2,nbVer:9,rssi:-58,abl:8",
            ["wlanIp"] = localAddress,
            ["capabilityBitmap"] = new[] { ShareCapability },
            ["bType"] = BusinessTypeShare,
            ["seqNo"] = Random.Shared.Next(0, 65536)
        };

        string json = JsonSerializer.Serialize(fields, JsonOptions);
        var body = new List<byte> { 0x40, 0x02, (byte)(messageId >> 8), (byte)(messageId & 0xFF) };
        int running = 0;
        AppendOption(body, ref running, 11, DiscoverUri);
        AppendOption(body, ref running, 12, "2");
        body.Add(0xFF);
        body.AddRange(Encoding.UTF8.GetBytes(json));
        body.Add(0x00);
        return [.. body];
    }

    private static bool TryParsePort(string? serviceData, out int port)
    {
        port = 0;
        if (string.IsNullOrEmpty(serviceData))
        {
            return false;
        }

        foreach (string item in serviceData.Split(','))
        {
            if (item.StartsWith("port:", StringComparison.Ordinal) &&
                int.TryParse(item[5..], out port) && port is > 0 and <= 65535)
            {
                return true;
            }
        }

        return false;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static void AppendOption(List<byte> body, ref int running, int number, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int delta = number - running;
        int deltaNibble = delta < 13 ? delta : delta < 269 ? 13 : 14;
        int lengthNibble = bytes.Length < 13 ? bytes.Length : bytes.Length < 269 ? 13 : 14;
        body.Add((byte)((deltaNibble << 4) | lengthNibble));
        if (deltaNibble == 13) { body.Add((byte)(delta - 13)); }
        else if (deltaNibble == 14) { body.Add((byte)((delta - 269) >> 8)); body.Add((byte)((delta - 269) & 0xFF)); }
        if (lengthNibble == 13) { body.Add((byte)(bytes.Length - 13)); }
        else if (lengthNibble == 14) { body.Add((byte)((bytes.Length - 269) >> 8)); body.Add((byte)((bytes.Length - 269) & 0xFF)); }
        body.AddRange(bytes);
        running = number;
    }

    public void Dispose()
    {
        cancellation?.Cancel();
        try
        {
            loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 关闭时的取消异常无需上报。
        }

        cancellation?.Dispose();
        socket.Dispose();
    }
}
