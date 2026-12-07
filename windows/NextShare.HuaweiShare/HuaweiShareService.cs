using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace NextShare.HuaweiShare;

/// <summary>
/// 华为分享接收服务：负责监听会话端口、完成握手并接收文件。
///
/// 流程：手机先靠 UDP 广播发现我们（见 <see cref="HuaweiDiscovery"/>），
/// 选中之后连上我们宣告的 TCP 端口，然后依次走
/// 打开 → 能力协商 → 公钥交换 → RSA 挑战换会话密钥 → 加密的接收清单 → 文件数据。
/// 前三步是明文，从 RSA 挑战开始内容全部加密。
/// </summary>
public sealed class HuaweiShareService : IDisposable
{
    private readonly HuaweiIdentity identity;
    private readonly string displayName;
    private readonly string localAddress;
    private readonly System.Net.Sockets.TcpListener listener;
    private readonly CancellationTokenSource cancellation = new();
    private HuaweiDiscovery? discovery;
    private Task? acceptLoop;

    public HuaweiShareService(HuaweiIdentity identity, string localAddress, string displayName)
    {
        this.identity = identity;
        this.localAddress = localAddress;
        this.displayName = displayName;

        listener = new System.Net.Sockets.TcpListener(IPAddress.Any, 0);
        listener.Start();
        SessionPort = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>宣告给手机的会话端口，手机就是连这里。</summary>
    public int SessionPort { get; }

    /// <summary>收到的文件最终落盘的目录。</summary>
    public string ReceiveDirectory { get; set; } = HuaweiSettings.DefaultReceiveDirectory();

    public event Action<string>? StatusChanged;

    public event Action<IReadOnlyList<string>>? FilesReceived;

    public event Action<long, long>? TransferProgress;

    public event Action<HuaweiPeer>? PeerSeen;

    public void Start()
    {
        discovery = new HuaweiDiscovery(identity, localAddress, SessionPort, displayName);
        discovery.PeerSeen += peer => PeerSeen?.Invoke(peer);
        discovery.Start();
        acceptLoop = Task.Run(() => AcceptLoopAsync(cancellation.Token));
        StatusChanged?.Invoke($"华为分享已开启，等待手机投送（端口 {SessionPort}）。");
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            System.Net.Sockets.TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                StatusChanged?.Invoke($"华为分享会话接入失败：{exception.Message}");
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }

    private async Task HandleClientAsync(System.Net.Sockets.TcpClient client, CancellationToken token)
    {
        string peer = client.Client.RemoteEndPoint?.ToString() ?? "未知设备";
        try
        {
            client.NoDelay = true;
            using NetworkStream stream = client.GetStream();
            await using CancellationTokenRegistration registration =
                token.Register(() => client.Close());

            if (!Handshake(stream))
            {
                return;
            }

            StatusChanged?.Invoke($"已与 {peer} 建立华为分享会话，等待文件清单…");
            byte[] sessionKey = currentSessionKey ?? throw new InvalidOperationException("会话密钥缺失。");
            byte[] offerBody = ReadEncryptedControl(stream, sessionKey);
            HuaweiOffer offer = HuaweiDfile.ParseOffer(offerBody);
            if (offer.FileCount <= 0)
            {
                StatusChanged?.Invoke("对端没有要发送的文件。");
                return;
            }

            StatusChanged?.Invoke($"正在接收 {offer.FileCount} 个文件（{FormatSize(offer.TotalBytes)}）…");
            string staging = Path.Combine(Path.GetTempPath(), "NextShare",
                "huawei-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(staging);
            IReadOnlyList<string> received = await HuaweiDfile.ReceiveAsync(
                stream, sessionKey, offer, staging,
                (done, total) => TransferProgress?.Invoke(done, total), token,
                localAddress: IPAddress.Parse(localAddress),
                deviceFingerprint: identity.Fingerprint,
                deviceNodeId: identity.NodeId(),
                deviceName: displayName).ConfigureAwait(false);

            IReadOnlyList<string> saved = Publish(received, staging);
            StatusChanged?.Invoke($"已接收 {saved.Count} 个文件。");
            FilesReceived?.Invoke(saved);
        }
        catch (Exception exception)
        {
            StatusChanged?.Invoke($"华为分享接收失败：{exception.Message}");
        }
        finally
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // 连接可能已经被对端关闭。
            }
        }
    }

    private byte[]? currentSessionKey;

    /// <summary>走完前四步明文交互；成功后会话密钥留在字段里。</summary>
    private bool Handshake(NetworkStream stream)
    {
        var timeout = TimeSpan.FromSeconds(15);
        HuaweiProtocol.Frame? opening = HuaweiProtocol.ReadFrame(stream, timeout);
        if (opening is null || opening.Module != HuaweiProtocol.ModuleJson)
        {
            return false;
        }

        using (JsonDocument document = JsonDocument.Parse(HuaweiProtocol.DecodeJsonPayload(opening.Payload)))
        {
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("CODE", out JsonElement code) || code.GetInt32() != 4)
            {
                return false;
            }

            if (!root.TryGetProperty("DST_BUS_NAME", out JsonElement destination) ||
                destination.GetString() != "IShareEcologyAuthSession")
            {
                return false;
            }
        }

        byte[] ack = HuaweiProtocol.BuildFrame(HuaweiProtocol.ModuleJson, 0,
            HuaweiProtocol.CommandResponse, HuaweiProtocol.EncodeJsonPayload(BuildOpeningAck()));
        stream.Write(ack, 0, ack.Length);

        // 能力协商：对端给出它支持的能力，我方回「接收方能力」。
        HuaweiProtocol.Frame? capability = HuaweiProtocol.ReadFrame(stream, timeout);
        if (capability is null)
        {
            return false;
        }

        HuaweiProtocol.ParseEnvelope(capability.Payload, out _);
        byte[] capabilityReply = BuildPlainEnvelope(HuaweiProtocol.Tlv(3, HuaweiProtocol.Tlv(1, [])));
        stream.Write(capabilityReply, 0, capabilityReply.Length);

        // 公钥交换：对端给公钥，我方回自己的公钥。
        HuaweiProtocol.Frame? publicKeyFrame = HuaweiProtocol.ReadFrame(stream, timeout);
        if (publicKeyFrame is null)
        {
            return false;
        }

        HuaweiProtocol.ParseEnvelope(publicKeyFrame.Payload, out _);
        HuaweiProtocol.Envelope publicKeyEnvelope =
            HuaweiProtocol.ParseEnvelope(publicKeyFrame.Payload, out _);
        ReadOnlySpan<byte> publicKey = HuaweiProtocol.UnwrapTlv(
            HuaweiProtocol.UnwrapTlv(publicKeyEnvelope.Body, 6), 1);
        byte[] peerPublic = HuaweiIdentity.ParsePublicKey(publicKey);
        byte[] publicKeyReply = BuildPlainEnvelope(
            HuaweiProtocol.Tlv(6, HuaweiProtocol.Tlv(2, identity.PublicDer)));
        stream.Write(publicKeyReply, 0, publicKeyReply.Length);

        // RSA 挑战：解开得到 16 字节 IV + 32 字节会话密钥材料。
        HuaweiProtocol.Frame? challengeFrame = HuaweiProtocol.ReadFrame(stream, timeout);
        if (challengeFrame is null)
        {
            return false;
        }

        HuaweiProtocol.Envelope challengeEnvelope =
            HuaweiProtocol.ParseEnvelope(challengeFrame.Payload, out _);
        if (challengeEnvelope.SecurityMode != HuaweiProtocol.SecurityRsa)
        {
            return false;
        }

        byte[] challenge = HuaweiProtocol.UnwrapTlv(
            HuaweiProtocol.UnwrapTlv(identity.DecryptChallenge(challengeEnvelope.Body), 6), 3).ToArray();
        if (challenge.Length != 48)
        {
            return false;
        }

        byte[] sessionKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        byte[] wrapped = HuaweiGcm.Encrypt(challenge.AsSpan(16).ToArray(), challenge.AsSpan(0, 16), sessionKey);
        byte[] encryptedKey = HuaweiIdentity.EncryptTo(peerPublic,
            HuaweiProtocol.Tlv(6, HuaweiProtocol.Tlv(4, wrapped)));
        byte[] metadata = HuaweiProtocol.Tlv(1, System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
        byte[] keyReply = HuaweiProtocol.BuildFrame(HuaweiProtocol.ModuleEnvelope, 0, HuaweiProtocol.CommandRequest,
            HuaweiProtocol.BuildEnvelope(Fingerprint, HuaweiProtocol.SecurityRsa, metadata, encryptedKey));
        stream.Write(keyReply, 0, keyReply.Length);
        currentSessionKey = sessionKey;
        return true;
    }

    private ReadOnlySpan<byte> Fingerprint => System.Text.Encoding.ASCII.GetBytes(identity.Fingerprint);

    private byte[] BuildPlainEnvelope(byte[] body)
    {
        return HuaweiProtocol.BuildFrame(HuaweiProtocol.ModuleEnvelope, 0, HuaweiProtocol.CommandRequest,
            HuaweiProtocol.BuildEnvelope(Fingerprint, HuaweiProtocol.SecurityPlaintext, [], body));
    }

    /// <summary>读一条 AES-GCM 控制帧并解密；nonce 放在信封的附加数据里。</summary>
    private static byte[] ReadEncryptedControl(NetworkStream stream, byte[] sessionKey)
    {
        HuaweiProtocol.Frame? frame = HuaweiProtocol.ReadFrame(stream, TimeSpan.FromSeconds(30))
            ?? throw new InvalidOperationException("对端没有发送文件清单。");
        HuaweiProtocol.Envelope envelope = HuaweiProtocol.ParseEnvelope(frame.Payload, out ReadOnlySpan<byte> metadata);
        if (envelope.SecurityMode != HuaweiProtocol.SecurityAes)
        {
            throw new InvalidOperationException($"预期加密信封，实际安全模式 {envelope.SecurityMode}。");
        }

        ReadOnlySpan<byte> nonce = HuaweiProtocol.UnwrapTlv(metadata, 1);
        return HuaweiGcm.Decrypt(sessionKey, nonce, envelope.Body);
    }

    private string BuildOpeningAck()
    {
        var fields = new Dictionary<string, object>
        {
            ["CODE"] = 4,
            ["DEVICE_ID"] = identity.DeviceId,
            ["PEER_NETWORK_ID"] = identity.DeviceId,
            ["API_VERSION"] = 2,
            ["PKG_NAME"] = "ohos.InterConnection.iShare",
            ["SRC_BUS_NAME"] = "IShareEcologyAuthSession",
            ["DST_BUS_NAME"] = "IShareEcologyAuthSession",
            ["REQ_ID"] = "0",
            ["MTU_SIZE"] = 39968,
            ["ROUTE_TYPE"] = 2
        };
        return JsonSerializer.Serialize(fields);
    }

    /// <summary>把暂存文件搬到接收目录；同名时加序号，绝覆盖已有文件。</summary>
    private IReadOnlyList<string> Publish(IReadOnlyList<string> staged, string stagingDirectory)
    {
        Directory.CreateDirectory(ReceiveDirectory);
        var saved = new List<string>();
        foreach (string path in staged)
        {
            string name = Path.GetFileName(path);
            string target = Path.Combine(ReceiveDirectory, name);
            for (int attempt = 1; File.Exists(target); attempt++)
            {
                target = Path.Combine(ReceiveDirectory,
                    $"{Path.GetFileNameWithoutExtension(name)} ({attempt}){Path.GetExtension(name)}");
            }

            File.Move(path, target);
            saved.Add(target);
        }

        try
        {
            Directory.Delete(stagingDirectory, recursive: true);
        }
        catch (IOException)
        {
            // 暂存目录留给系统清理即可，不影响用户拿到文件。
        }

        return saved;
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    public void Dispose()
    {
        cancellation.Cancel();
        discovery?.Dispose();
        try
        {
            listener.Stop();
        }
        catch (Exception)
        {
            // 监听器可能已经停止。
        }

        try
        {
            acceptLoop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 关闭时的取消异常无需上报。
        }

        cancellation.Dispose();
    }
}
