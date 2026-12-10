using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NextShare.HuaweiShare;

/// <summary>
/// 手机在控制通道里给出的接收清单。
/// <para>
/// <see cref="SingleName"/> 与 <see cref="Names"/> 都是**提示**：真正的文件名、大小
/// 以随后 DFile 清单帧为准。多文件清单里手机可能只给一个汇总名，这时两者都为 null。
/// </para>
/// </summary>
public sealed record HuaweiOffer(int FileCount, long TotalBytes, string? SingleName, IReadOnlyList<string>? Names);

public static class HuaweiDfile
{
    /// <summary>DFile 用 uint16 表达文件号，因此一批最多这么多个文件。</summary>
    public const int MaxFiles = ushort.MaxValue;

    /// <summary>清单里总大小的合理上限。8 TiB 远高于任何局域网传输，超出只能视为清单不可信。</summary>
    public const long MaxTotalBytes = 8L * 1024 * 1024 * 1024 * 1024;

    /// <summary>应用层信封里包裹文件清单的那个命令号。</summary>
    private const int OfferCommandTag = 7;

    /// <summary>单个 TLV 列表允许的字段数，防止畸形清单把解析拖成无限循环。</summary>
    private const int MaxOfferFields = 32;

    /// <summary>
    /// 解析已解密的应用层正文（外层 tag 7 包裹的 TLV 列表），取出文件数量、总大小与文件名。
    ///
    /// 这里只做**结构**校验：字段是否存在、数字是否只由十进制数字组成、数量与总大小是否落在
    /// 协议能表达的范围内。文件名是否安全、能否落盘，由 <see cref="ReceiveAsync"/> 在真正写盘前处理——
    /// 清单只是手机的自述，不能当成路径。
    /// </summary>
    /// <exception cref="FormatException">清单缺字段、重复、被截断或数值越界。</exception>
    public static HuaweiOffer ParseOffer(ReadOnlySpan<byte> decryptedEnvelopeBody)
    {
        if (decryptedEnvelopeBody.Length < 4)
        {
            throw new FormatException("接收清单为空或过短。");
        }

        // 外层是「命令 TLV 列表」，文件清单整体是其中 tag 7 的值。
        ReadOnlySpan<byte> fields = default;
        bool foundOffer = false;
        int offset = 0;
        int outerCount = 0;
        while (offset < decryptedEnvelopeBody.Length)
        {
            if (++outerCount > MaxOfferFields)
            {
                throw new FormatException("接收清单的命令过多。");
            }

            int tag = HuaweiProtocol.ReadVarint(decryptedEnvelopeBody, ref offset);
            int length = HuaweiProtocol.ReadVarint(decryptedEnvelopeBody, ref offset);
            if (length > decryptedEnvelopeBody.Length - offset)
            {
                throw new FormatException("接收清单的命令被截断。");
            }

            if (tag == OfferCommandTag)
            {
                if (foundOffer)
                {
                    throw new FormatException("接收清单里出现了多个文件清单命令。");
                }

                foundOffer = true;
                fields = decryptedEnvelopeBody.Slice(offset, length);
            }

            offset += length;
        }

        if (!foundOffer)
        {
            throw new FormatException("接收清单里没有文件清单命令。");
        }

        var items = new List<(int Tag, byte[] Value)>();
        offset = 0;
        while (offset < fields.Length)
        {
            if (items.Count >= MaxOfferFields)
            {
                throw new FormatException("接收清单的字段过多。");
            }

            int tag = HuaweiProtocol.ReadVarint(fields, ref offset);
            int length = HuaweiProtocol.ReadVarint(fields, ref offset);
            if (length > fields.Length - offset)
            {
                throw new FormatException("接收清单的字段被截断。");
            }

            foreach ((int existing, _) in items)
            {
                if (existing == tag)
                {
                    throw new FormatException($"接收清单的字段 {tag} 重复。");
                }
            }

            items.Add((tag, fields.Slice(offset, length).ToArray()));
            offset += length;
        }

        int IndexOf(int tag)
        {
            for (int index = 0; index < items.Count; index++)
            {
                if (items[index].Tag == tag)
                {
                    return index;
                }
            }

            return -1;
        }

        // 数量：3 是条目数，6 是文件数。实测与参考实现都按 3 对账，所以优先信它；
        // 6 只在 3 缺失时兜底。两者在有文件夹的清单里可能不同，那属于我们本来就不支持的形态，
        // 不必在这里用一致性检查把还能收的文件批次一并否掉。
        int countIndex = IndexOf(3);
        if (countIndex < 0)
        {
            countIndex = IndexOf(6);
        }

        if (countIndex < 0)
        {
            throw new FormatException("接收清单缺少文件数量。");
        }

        if (!TryReadUnsigned(items[countIndex].Value, out ulong countValue) ||
            countValue is < 1 || countValue > MaxFiles)
        {
            throw new FormatException("接收清单的文件数量超出协议范围。");
        }

        int totalIndex = IndexOf(4);
        if (totalIndex < 0)
        {
            throw new FormatException("接收清单缺少总大小。");
        }

        if (!TryReadUnsigned(items[totalIndex].Value, out ulong totalValue) || totalValue > MaxTotalBytes)
        {
            throw new FormatException("接收清单的总大小超出合理范围。");
        }

        string? singleName = null;
        IReadOnlyList<string>? names = null;
        int nameIndex = IndexOf(7);
        if (nameIndex >= 0 && items[nameIndex].Value.Length > 0)
        {
            string text = HuaweiDfileFileList.DecodeName(items[nameIndex].Value);
            if (text.Contains('\0'))
            {
                throw new FormatException("接收清单里的文件名含有空字符。");
            }

            // 苹果兼容路线会把 tag 7 填成「扩展名 → 数量」的 JSON 摘要。那不是文件名，
            // 当成文件名会凭空造出一个 .json 文件；宁可留空，交给 DFile 清单给出真名。
            if (!IsExtensionSummary(text))
            {
                string[] parts = text.Split('|', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 1)
                {
                    singleName = parts[0];
                    names = [parts[0]];
                }
                else if (parts.Length > 1)
                {
                    names = parts;
                }
            }
        }

        return new HuaweiOffer((int)countValue, (long)totalValue, singleName, names);
    }

    /// <summary>
    /// 接收整批文件。调用前必须已经完成握手、并且已经解出接收清单（见 <see cref="ParseOffer"/>）。
    ///
    /// <para>
    /// <b>调用方需要做的</b>：把会话 TCP 流交进来即可。本方法会自己发「接收」回执（<c>user_confirm</c>）、
    /// 应答网络/逻辑地址交换、完成元数据交换，并在本地**另起两个监听端口**等手机连进来：
    /// 一个是预览通道（手机先在它上面送文件预览，收到 <c>previewOK</c> 才会开始发数据），
    /// 一个是 DFile 文件通道（真正的文件内容）。两个端口由本方法挑选并通过
    /// <paramref name="onPortNeeded"/> 报给调用方（通常只用来放行防火墙），协议本身靠控制通道回传，
    /// 调用方<b>不需要</b>自己建监听、也不需要把端口告诉手机。
    /// </para>
    /// <para>
    /// 成功返回的前提是文件通道上收到了手机的完成确认（对端收到我们的 DONE 后回的 kind 7 空帧）。
    /// 缺少这一步时手机的界面不会显示传输成功，所以本方法不会提前返回。
    /// </para>
    /// </summary>
    /// <param name="stream">已建立且已完成握手的 TCP 流，读位置正好在接收清单之后。</param>
    /// <param name="sessionKey">握手换来的 32 字节会话密钥。</param>
    /// <param name="offer"><see cref="ParseOffer"/> 的结果。</param>
    /// <param name="stagingDirectory">暂存目录；成功后收到的文件就放在这里（不会再建子目录）。</param>
    /// <param name="progress">
    /// (已接收字节, 总字节)。在接收线程上同步触发，但每 64 KiB 最多一次、每个文件收完时一次，
    /// 避免高频回调把 UI 线程刷爆；调用方若要更新界面请自行切回 UI 线程。
    /// 回调抛出的异常会被忽略，不影响接收结果。
    /// </param>
    /// <param name="cancellationToken">取消令牌。取消后不留下半截文件。</param>
    /// <param name="onPortNeeded">
    /// 每绑定一个监听端口回调一次（预览通道一次，文件通道一次）。用于放行防火墙；
    /// 不关心可以传 null。
    /// </param>
    /// <param name="localAddress">
    /// 要宣告给手机的本机地址。默认从 <paramref name="stream"/> 的本地端点取，
    /// 只有在流被包装过、拿不到端点时才需要显式指定。
    /// </param>
    /// <param name="deviceFingerprint">
    /// 本机在信封里使用的 16 位十六进制指纹，通常就是握手阶段用的那一个。
    /// 缺省用 16 个 '0'：手机目前不校验它，但保持与握手一致更稳妥。
    /// </param>
    /// <param name="deviceNodeId">
    /// 本机的 MetaNode 标识（64 位十六进制）。缺省按会话密钥派生一个会话内稳定的值；
    /// 手机只把它当标识回显。
    /// </param>
    /// <param name="deviceName">
    /// 会在元数据里报给手机的本机名称。缺省用计算机名；调用方有更好的显示名时应当传进来。
    /// </param>
    /// <returns>最终文件的完整路径，按落盘顺序排列。</returns>
    public static Task<IReadOnlyList<string>> ReceiveAsync(
        Stream stream,
        byte[] sessionKey,
        HuaweiOffer offer,
        string stagingDirectory,
        Action<long, long>? progress,
        CancellationToken cancellationToken,
        Action<int>? onPortNeeded = null,
        IPAddress? localAddress = null,
        string? deviceFingerprint = null,
        string? deviceNodeId = null,
        string? deviceName = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(sessionKey);
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        if (!stream.CanRead)
        {
            throw new ArgumentException("会话流不可读。", nameof(stream));
        }

        if (sessionKey.Length != 32)
        {
            throw new ArgumentException("会话密钥必须是 32 字节。", nameof(sessionKey));
        }

        if (offer.FileCount is < 1 or > MaxFiles)
        {
            throw new ArgumentException("接收清单的文件数量超出协议范围。", nameof(offer));
        }

        if (offer.TotalBytes is < 0 or > MaxTotalBytes)
        {
            throw new ArgumentException("接收清单的总大小超出合理范围。", nameof(offer));
        }

        Directory.CreateDirectory(stagingDirectory);
        var session = new HuaweiDfileSession(
            stream, sessionKey, offer, stagingDirectory, progress, cancellationToken,
            onPortNeeded, localAddress, deviceFingerprint, deviceNodeId, deviceName);
        return session.RunAsync();
    }

    private static bool TryReadUnsigned(ReadOnlySpan<byte> text, out ulong value)
    {
        value = 0;
        if (text.Length is < 1 or > 20)
        {
            return false;
        }

        foreach (byte current in text)
        {
            if (current is < (byte)'0' or > (byte)'9')
            {
                return false;
            }

            ulong digit = (ulong)(current - '0');
            if (value > (ulong.MaxValue - digit) / 10)
            {
                return false;
            }

            value = value * 10 + digit;
        }

        return true;
    }

    private static bool IsExtensionSummary(string text)
    {
        string trimmed = text.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{')
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(trimmed);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// 一次接收的完整状态机。
///
/// 控制通道（调用方给的流）、预览通道、文件通道是三条独立的 TCP 连接，手机按
/// 「控制通道发端点请求 → 连我们的端口 → 握手」的顺序推进，所以三条必须并发推进：
/// 手机在预览通道握手完成之前不会发文件通道请求。这里的做法是控制通道跑一个泵，
/// 预览通道跑一个后台任务，文件通道由主流程接管。
/// </summary>
internal sealed class HuaweiDfileSession
{
    private const int ChannelModule = 21;
    private const int ByteHandshakeModule = 6;
    private const int ByteEndpointModule = 16;
    private const int FileEndpointModule = 17;
    private const uint MetaInfoType = 0xFFFF0002;
    private const uint MetaAckType = 0xFFFF0008;
    private const uint EndpointType = 0xFFFF0004;
    private const string PackageName = "ohos.InterConnection.iShare";

    /// <summary>预览载荷的预算。手机连拍缩略图可能到几十 MB，不能用控制帧的那个上限。</summary>
    private const int PreviewBudget = 64 * 1024 * 1024;

    /// <summary>预览通道的加密开销：12 字节 nonce + 16 字节标签。</summary>
    private const int ByteFrameOverhead = 28;

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan AcceptTimeout = TimeSpan.FromSeconds(30);
    private static readonly byte[] MetaAckText = Encoding.ASCII.GetBytes("META_DEVICE_INFO_ACK\0");
    private static readonly byte[] PreviewOkText = Encoding.ASCII.GetBytes("previewOK");

    private readonly Stream control;
    private readonly HuaweiFrameReader reader;
    private readonly byte[] sessionKey;
    private readonly HuaweiOffer offer;
    private readonly string stagingDirectory;
    private readonly Action<long, long>? progress;
    private readonly CancellationToken callerToken;
    private readonly Action<int>? onPortNeeded;
    private readonly IPAddress advertiseAddress;
    private readonly IPAddress? peerAddress;
    private readonly byte[] fingerprint;
    private readonly string nodeId;
    private readonly string localIp;
    private readonly string displayName;
    private readonly byte[] headerBuffer = new byte[HuaweiProtocol.HeaderBytes];

    private CancellationTokenSource? idle;
    private TcpListener? byteListener;
    private TcpListener? fileListener;
    private Task? byteChannel;
    private byte[]? fileKey;
    private Exception? byteChannelFailure;
    private bool metaAllowed;
    private bool phoneCancelled;
    private int outboundSequence;

    public HuaweiDfileSession(
        Stream control,
        byte[] sessionKey,
        HuaweiOffer offer,
        string stagingDirectory,
        Action<long, long>? progress,
        CancellationToken callerToken,
        Action<int>? onPortNeeded,
        IPAddress? localAddress,
        string? deviceFingerprint,
        string? deviceNodeId,
        string? deviceName)
    {
        this.control = control;
        this.sessionKey = sessionKey;
        this.offer = offer;
        this.stagingDirectory = stagingDirectory;
        this.progress = progress;
        this.callerToken = callerToken;
        this.onPortNeeded = onPortNeeded;
        reader = new HuaweiFrameReader(control);

        if (control is NetworkStream network)
        {
            peerAddress = (network.Socket.RemoteEndPoint as IPEndPoint)?.Address;
            IPAddress? local = (network.Socket.LocalEndPoint as IPEndPoint)?.Address;
            advertiseAddress = Normalize(localAddress ?? local ?? IPAddress.Loopback);
        }
        else
        {
            advertiseAddress = Normalize(localAddress ?? IPAddress.Loopback);
        }

        localIp = advertiseAddress.ToString();
        displayName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
        fingerprint = ResolveFingerprint(deviceFingerprint);
        nodeId = ResolveNodeId(deviceNodeId, sessionKey);
    }

    public async Task<IReadOnlyList<string>> RunAsync()
    {
        idle = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        idle.CancelAfter(IdleTimeout);
        CancellationToken token = idle.Token;
        Task? pump = null;
        Task? watcher = null;
        try
        {
            // 先回执「接收」：手机要看到它才会继续走地址交换与通道申请。
            await SendApplicationAsync(
                HuaweiProtocol.Tlv(1, HuaweiProtocol.Tlv(1, Encoding.ASCII.GetBytes("user_confirm"))), token)
                .ConfigureAwait(false);

            var fileReady = new TaskCompletionSource<TcpListener>(TaskCreationOptions.RunContinuationsAsynchronously);
            pump = PumpControlAsync(fileReady, token);

            Task first = await Task.WhenAny(pump, fileReady.Task).ConfigureAwait(false);
            if (first == pump && !fileReady.Task.IsCompleted)
            {
                // 泵自己结束了：把它的异常原样抛出，比等 90 秒超时有用得多。
                await pump.ConfigureAwait(false);
                throw new InvalidDataException("控制通道在文件通道建立之前就结束了。");
            }

            TcpListener listener = await fileReady.Task.ConfigureAwait(false);
            await pump.ConfigureAwait(false);
            pump = null;

            using TcpClient client = await AcceptAsync(listener, "文件通道", token).ConfigureAwait(false);
            byte[] key = fileKey ?? throw new InvalidDataException("文件通道的会话密钥缺失。");

            // 文件数据流动期间控制通道只剩「取消」这一件事，用旁路任务盯着即可。
            watcher = WatchControlAsync(token);
            return await ReceiveFilesAsync(client, key, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            if (phoneCancelled)
            {
                throw new InvalidDataException("手机取消了这次传输。");
            }

            if (byteChannelFailure is not null)
            {
                throw new InvalidDataException($"预览通道失败：{byteChannelFailure.Message}", byteChannelFailure);
            }

            throw new TimeoutException($"等待手机数据超时（{IdleTimeout.TotalSeconds:0} 秒没有任何进展）。");
        }
        finally
        {
            idle.Cancel();
            await DrainAsync(byteChannel).ConfigureAwait(false);
            await DrainAsync(watcher).ConfigureAwait(false);
            await DrainAsync(pump).ConfigureAwait(false);
            byteListener?.Stop();
            fileListener?.Stop();
            idle.Dispose();
        }
    }

    // ── 控制通道 ────────────────────────────────────────────────────────────

    private async Task PumpControlAsync(TaskCompletionSource<TcpListener> fileReady, CancellationToken token)
    {
        while (true)
        {
            HuaweiProtocol.Frame? frame = await ReadControlFrameAsync(token).ConfigureAwait(false);
            if (frame is null)
            {
                throw new InvalidDataException("控制通道在文件通道建立之前就被手机关闭了。");
            }

            ResetIdle();
            if (frame.Module == HuaweiProtocol.ModuleEnvelope)
            {
                await HandleApplicationAsync(frame.Payload, token).ConfigureAwait(false);
            }
            else if (frame.Module == ChannelModule)
            {
                if (await HandleChannelAsync(frame.Payload, fileReady, token).ConfigureAwait(false))
                {
                    return;
                }
            }
            else
            {
                throw new InvalidDataException($"文件接收阶段收到未知模块 {frame.Module} 的会话帧。");
            }
        }
    }

    private async Task HandleApplicationAsync(byte[] payload, CancellationToken token)
    {
        byte[] body = OpenApplication(payload, "控制命令");
        foreach ((int tag, byte[] value) in ParseTlvList(body))
        {
            switch (tag)
            {
                case 1:
                    ThrowIfCancelled(value);
                    break;
                case 4:
                    CheckNetworkRequest(value);
                    await SendApplicationAsync(BuildNetworkReply(), token).ConfigureAwait(false);
                    break;
                case 10:
                    CheckLogicalAddress(value);
                    metaAllowed = true;
                    await SendApplicationAsync(
                        HuaweiProtocol.Tlv(10, HuaweiProtocol.Tlv(1, Encoding.UTF8.GetBytes(localIp))), token)
                        .ConfigureAwait(false);
                    break;
                default:
                    // 未知命令按前向兼容忽略：手机版本升级不该让已开始的接收卡死。
                    break;
            }
        }
    }

    private static void ThrowIfCancelled(byte[] value)
    {
        foreach ((int tag, byte[] field) in ParseTlvList(value))
        {
            if (tag != 1)
            {
                continue;
            }

            string text = Encoding.ASCII.GetString(field);
            if (text is "user_reject" or "senderCancel" or "receiverCancel")
            {
                throw new InvalidDataException("手机取消了这次传输。");
            }
        }
    }

    private void CheckNetworkRequest(byte[] value)
    {
        byte[]? address = null;
        foreach ((int tag, byte[] field) in ParseTlvList(value))
        {
            if (tag == 4)
            {
                address = field;
            }
        }

        if (address is null)
        {
            throw new InvalidDataException("网络信息请求里没有地址字段。");
        }

        // 手机自报的地址与内核看到的来源地址不一致是常态而不是攻击：
        // 双网卡手机、热点/NAT、IPv4 与 IPv4-mapped IPv6 都会让两者对不上。
        // 我们从不主动连这个地址，把它当硬性条件会让正常传输整批失败——
        // 因此只作旁证，真正的边界是下面 AcceptChannel 里对第二条连接的来源校验。
        _ = AnnouncedAddressMatches(peerAddress, Encoding.ASCII.GetString(address));
    }

    private void CheckLogicalAddress(byte[] value)
    {
        byte[]? address = null;
        foreach ((int tag, byte[] field) in ParseTlvList(value))
        {
            if (tag == 1)
            {
                address = field;
            }
        }

        if (address is null || peerAddress is null)
        {
            return;
        }

        // 同上：逻辑地址只是手机自报的旁证，不一致时继续用内核给出的来源地址。
        _ = AnnouncedAddressMatches(peerAddress, Encoding.UTF8.GetString(address));
    }

    /// <summary>
    /// 手机自报地址与 TCP 来源是否一致。只用于判断，不作为失败条件：
    /// 两者不一致时我们仍然只信任内核给出的对端地址，因此没有安全损失。
    /// </summary>
    internal static bool AnnouncedAddressMatches(IPAddress? peer, string? announced)
    {
        if (peer is null || string.IsNullOrWhiteSpace(announced))
        {
            return false;
        }

        return IPAddress.TryParse(announced, out IPAddress? claimed) &&
            Normalize(claimed).Equals(Normalize(peer));
    }

    private byte[] BuildNetworkReply()
    {
        return HuaweiProtocol.Tlv(5, Combine(
            HuaweiProtocol.Tlv(1, []),
            HuaweiProtocol.Tlv(2, []),
            HuaweiProtocol.Tlv(3, Encoding.ASCII.GetBytes("true")),
            HuaweiProtocol.Tlv(4, Encoding.UTF8.GetBytes(localIp))));
    }

    private async Task<bool> HandleChannelAsync(
        byte[] payload, TaskCompletionSource<TcpListener> fileReady, CancellationToken token)
    {
        ChannelMessage message = OpenChannelMessage(payload);
        switch (message.Type)
        {
            case MetaInfoType:
                if (!metaAllowed)
                {
                    throw new InvalidDataException("手机在逻辑地址交换之前就发来了设备元数据。");
                }

                ValidateMetaInfo(message.Body);
                await SendChannelAsync(MetaInfoType, 5, 0, 0, BuildMetaInfo(), token).ConfigureAwait(false);
                await SendChannelAsync(MetaAckType, 5, message.Sequence, 0, MetaAckText, token).ConfigureAwait(false);
                return false;

            case MetaAckType:
                return false;

            case EndpointType:
                return await HandleEndpointAsync(message, fileReady, token).ConfigureAwait(false);

            default:
                return false;
        }
    }

    private async Task<bool> HandleEndpointAsync(
        ChannelMessage message, TaskCompletionSource<TcpListener> fileReady, CancellationToken token)
    {
        using JsonDocument document = ParseJson(message.Body, "通道端点");
        JsonElement root = document.RootElement;

        if (message.Module == ByteEndpointModule)
        {
            if (byteListener is not null)
            {
                throw new InvalidDataException("手机重复申请了预览通道。");
            }

            if (RequireInt32(root, "CODE") != 3)
            {
                throw new InvalidDataException("预览通道请求的 CODE 不是 3。");
            }

            CheckAdvertisedAddress(root, "P2P_IP");
            TcpListener listener = CreateListener(out int bytePort);
            byteListener = listener;
            await SendChannelAsync(EndpointType, ByteEndpointModule, message.Sequence, 1,
                BuildByteEndpoint(bytePort), token).ConfigureAwait(false);
            byteChannel = RunByteChannelAsync(listener, token);
            // 手机必须先在这个通道上收到 previewOK 才会发文件，所以它一失败整次接收就没救了：
            // 记下原因并结束会话，比让主流程干等 90 秒超时有用得多。
            _ = byteChannel.ContinueWith(
                finished => FailByteChannel(finished),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return false;
        }

        if (message.Module == FileEndpointModule)
        {
            if (fileListener is not null)
            {
                throw new InvalidDataException("手机重复申请了文件通道。");
            }

            if (RequireInt32(root, "CODE") != 1538)
            {
                throw new InvalidDataException("文件通道请求的 CODE 不是 1538。");
            }

            CheckAdvertisedAddress(root, "MY_IP");
            fileKey = ReadSessionKey(root);
            TcpListener listener = CreateListener(out int filePort);
            fileListener = listener;
            await SendChannelAsync(EndpointType, FileEndpointModule, message.Sequence, 1,
                BuildFileEndpoint(filePort), token).ConfigureAwait(false);
            fileReady.TrySetResult(listener);
            return true;
        }

        throw new InvalidDataException($"未知的通道端点模块 {message.Module}。");
    }

    /// <summary>
    /// 手机自报的地址只用来和 TCP 来源互相印证——我们从不主动连它，
    /// 真正的信任边界是控制连接的对端地址与预览/文件连接的对端地址一致。
    /// 因此这里不一致时**不**中止：多网卡、热点、IPv6 映射都会让它对不上。
    /// </summary>
    private void CheckAdvertisedAddress(JsonElement root, string name)
    {
        if (peerAddress is null || !root.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return;
        }

        _ = AnnouncedAddressMatches(peerAddress, value.GetString());
    }


    private byte[] BuildByteEndpoint(int port) => EncodeJson(new Dictionary<string, object>
    {
        ["CODE"] = 3,
        ["P2P_IP"] = localIp,
        ["P2P_PORT"] = port
    });

    private byte[] BuildFileEndpoint(int port) => EncodeJson(new Dictionary<string, object>
    {
        ["MY_CHANNEL_ID"] = 1,
        ["P2P_PORT"] = port,
        ["MY_IP"] = localIp,
        ["CODE"] = 1538,
        ["STREAM_TYPE"] = 255,
        ["PKG_NAME"] = PackageName,
        ["BUSINESS_TYPE"] = 3,
        ["API_VERSION"] = 0,
        ["TRANS_CAPABILITY"] = 0,
        ["UDP_CHANNEL_CAPABILITY"] = 0
    });

    private byte[] BuildMetaInfo() => EncodeJson(new Dictionary<string, object>
    {
        ["DEVICE_NAME"] = displayName,
        ["DEVICE_TYPE_ID"] = 12,
        ["META_NODE_ID"] = nodeId,
        ["FLAG"] = 100
    });

    private static void ValidateMetaInfo(byte[] body)
    {
        string text = HuaweiProtocol.DecodeJsonPayload(body);
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("手机的设备元数据不是 JSON 对象。");
            }
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("手机的设备元数据不是合法 JSON。", error);
        }
    }

    // ── 预览通道 ────────────────────────────────────────────────────────────

    private async Task RunByteChannelAsync(TcpListener listener, CancellationToken token)
    {
        using TcpClient client = await AcceptAsync(listener, "预览通道", token).ConfigureAwait(false);
        using NetworkStream stream = client.GetStream();
        var byteReader = new HuaweiFrameReader(stream);

        byte[] handshakeHeader = new byte[HuaweiProtocol.HeaderBytes];
        if (!await byteReader.ReadExactAsync(handshakeHeader, token).ConfigureAwait(false))
        {
            throw new InvalidDataException("预览通道在握手之前就关闭了。");
        }

        ResetIdle();
        uint type = BinaryPrimitives.ReadUInt32LittleEndian(handshakeHeader);
        int module = BinaryPrimitives.ReadInt32LittleEndian(handshakeHeader.AsSpan(4));
        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(handshakeHeader.AsSpan(8));
        int flags = BinaryPrimitives.ReadInt32LittleEndian(handshakeHeader.AsSpan(16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(handshakeHeader.AsSpan(20));
        if (type != HuaweiProtocol.Magic || module != ByteHandshakeModule || flags is not (0x90 or 0x94) ||
            length is < ByteFrameOverhead or > PreviewBudget + ByteFrameOverhead)
        {
            throw new InvalidDataException("预览通道的握手帧格式不对。");
        }

        byte[] handshake = new byte[length];
        if (!await byteReader.ReadExactAsync(handshake, token).ConfigureAwait(false))
        {
            throw new EndOfStreamException("预览通道的握手帧被截断。");
        }

        using JsonDocument request = ParseJson(DecryptBody(sessionKey, handshake), "预览通道握手");
        if (RequireInt32(request.RootElement, "CODE") != 1)
        {
            throw new InvalidDataException("预览通道握手的 CODE 不是 1。");
        }

        byte[] byteKey = ReadSessionKey(request.RootElement);
        await stream.WriteAsync(
            SealChannelInner(sessionKey, type, ByteHandshakeModule, sequence, flags | 1, BuildByteHandshakeReply()),
            token).ConfigureAwait(false);

        ResetIdle();
        byte[] sizeFrame = new byte[16];
        if (!await byteReader.ReadExactAsync(sizeFrame, token).ConfigureAwait(false))
        {
            throw new InvalidDataException("预览通道在发送预览数据之前就关闭了。");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(sizeFrame);
        uint dataFlags = BinaryPrimitives.ReadUInt32LittleEndian(sizeFrame.AsSpan(8));
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(sizeFrame.AsSpan(12));
        if (magic != HuaweiProtocol.Magic || dataFlags != 0 ||
            size < ByteFrameOverhead || size > PreviewBudget + ByteFrameOverhead)
        {
            throw new InvalidDataException("预览数据帧的格式不对。");
        }

        byte[] previewFrame = new byte[(int)size];
        if (!await byteReader.ReadExactAsync(previewFrame, token).ConfigureAwait(false))
        {
            throw new EndOfStreamException("预览数据被截断。");
        }

        byte[] envelope = DecryptBody(byteKey, previewFrame);
        // 预览是「会话信封里再套一层」：外层用手机在握手里给的字节密钥，
        // 里层仍是会话密钥的 AES-GCM 信封，两层都要验，缺一层就只是解密了未经认证的数据。
        ValidatePreview(OpenApplication(envelope, "文件预览"));

        byte[] ack = SealByteFrame(byteKey, 0, 0,
            SealApplication(HuaweiProtocol.Tlv(1, HuaweiProtocol.Tlv(8, PreviewOkText))));
        await stream.WriteAsync(ack, token).ConfigureAwait(false);

        // 预览确认之后这条连接就没用了：有的手机自己关，有的留着，都不影响 DFile。
    }

    private byte[] BuildByteHandshakeReply() => EncodeJson(new Dictionary<string, object>
    {
        ["CODE"] = 1,
        ["API_VERSION"] = 2,
        ["MTU_SIZE"] = PreviewBudget,
        ["DEVICE_ID"] = nodeId,
        ["PKG_NAME"] = PackageName,
        ["TRANS_CAPABILITY"] = 0,
        ["AUTH_STATE"] = string.Empty
    });

    /// <summary>
    /// 预览只是一段提示：真正的大小、文件名以 DFile 清单为准。这里只确认结构，
    /// 且**绝不**把预览里的名字或缩略图当成落盘依据。
    /// </summary>
    private static void ValidatePreview(byte[] application)
    {
        List<(int Tag, byte[] Value)> commands = ParseTlvList(application);
        if (commands.Count != 1 || commands[0].Tag != 8)
        {
            throw new InvalidDataException("预览命令不是文件预览。");
        }

        List<(int Tag, byte[] Value)> fields = ParseTlvList(commands[0].Value);
        int[] tags = new int[fields.Count];
        for (int index = 0; index < fields.Count; index++)
        {
            tags[index] = fields[index].Tag;
        }

        bool layout = tags.SequenceEqual([11]) ||
                      tags.SequenceEqual([11, 12]) ||
                      tags.SequenceEqual([11, 13]) ||
                      tags.SequenceEqual([11, 12, 13]);
        if (!layout)
        {
            throw new InvalidDataException("预览字段的布局不是已知形态。");
        }

        if (fields[0].Value.Length is < 1 or > PreviewBudget)
        {
            throw new InvalidDataException("预览里的文件名长度不合理。");
        }

        HuaweiDfileFileList.DecodeName(fields[0].Value);
        for (int index = 1; index < fields.Count; index++)
        {
            if (fields[index].Value.Length > PreviewBudget)
            {
                throw new InvalidDataException("预览里的附加数据超出预算。");
            }
        }
    }

    // ── 文件通道 ────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<string>> ReceiveFilesAsync(TcpClient client, byte[] key, CancellationToken token)
    {
        using NetworkStream stream = client.GetStream();
        var connection = new HuaweiDfileConnection(stream);
        var staging = new HuaweiStagingArea(offer, stagingDirectory, progress);
        var state = new DfileState();
        byte[] scratch = new byte[HuaweiDfileFrame.MaxPayloadBytes];
        try
        {
            while (true)
            {
                if (!await connection.ReadAsync(token).ConfigureAwait(false))
                {
                    throw new InvalidDataException("手机在传输完成之前关闭了文件通道。");
                }

                ResetIdle();
                HuaweiDfileHeader header = connection.Header;
                ReadOnlyMemory<byte> payload = connection.Payload;
                switch (header.Kind)
                {
                    case HuaweiDfileFrame.KindSettings:
                        if (state.Settings is not null)
                        {
                            throw new InvalidDataException("手机重复发送了 DFile 参数帧。");
                        }

                        state.Settings = ParseSettings(payload);
                        await connection.WriteAsync(
                            HuaweiDfileFrame.Pack(HuaweiDfileFrame.KindSettings, 0, 0, 0, HuaweiDfileSettings.EncodeReply()),
                            token).ConfigureAwait(false);
                        break;

                    case HuaweiDfileFrame.KindKeepAlive:
                    case HuaweiDfileFrame.KindFlowControl:
                        break;

                    case HuaweiDfileFrame.KindFileHeader:
                    {
                        RequireSettings(state);
                        ushort[] acknowledged = AcceptFileList(state, header, payload, key, staging);
                        await connection.WriteAsync(
                            SealControl(key, HuaweiDfileFrame.KindHeaderAck, state.Transaction, BuildIdList(acknowledged, 0, acknowledged.Length)),
                            token).ConfigureAwait(false);
                        break;
                    }

                    case HuaweiDfileFrame.KindData:
                    {
                        RequireSettings(state);
                        if (!state.HeaderSeen || header.Transaction != state.Transaction)
                        {
                            throw new InvalidDataException("数据块出现在文件清单之前，或事务号不一致。");
                        }

                        HuaweiDataChunk chunk = HuaweiDfileCipher.OpenData(
                            key, header, payload.Span, state.Settings!.SupportsEncryptedHeaders, scratch);
                        AcceptDataChunk(state, header, chunk, staging, scratch);
                        break;
                    }

                    case HuaweiDfileFrame.KindDoneAck:
                    {
                        RequireSettings(state);
                        if (!state.DoneSent)
                        {
                            throw new InvalidDataException("手机在文件收完之前就发来了完成确认。");
                        }

                        if (header.Session != 0 || header.Flags != 0 || header.Transaction != state.Transaction)
                        {
                            throw new InvalidDataException("完成确认的帧头不符合约定。");
                        }

                        if (OpenControlPayload(key, header, payload, state.Settings!.SupportsEncryptedHeaders).Length != 0)
                        {
                            throw new InvalidDataException("完成确认的明文不是空载荷。");
                        }

                        staging.ReportFinal();
                        return staging.Finish();
                    }

                    case HuaweiDfileFrame.KindReset:
                        throw new InvalidDataException(
                            $"手机重置了文件通道（代码 {ReadResetCode(payload)}）。");

                    default:
                        throw new InvalidDataException(
                            $"文件接收阶段收到不支持的 DFile 帧：{HuaweiDfileFrame.DescribeKind(header.Kind)}。");
                }

                if (!state.DoneSent && AllFilesComplete(state))
                {
                    await SendDoneAsync(connection, state, key, token).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            staging.Abort();
            throw;
        }
    }

    private static HuaweiDfileSettings ParseSettings(ReadOnlyMemory<byte> payload)
    {
        HuaweiDfileSettings settings = HuaweiDfileSettings.Parse(payload.Span);
        if (!settings.IsWireless)
        {
            throw new InvalidDataException("手机没有使用 WLAN 连接类型。");
        }

        if (!settings.SupportsEncryptedHeaders)
        {
            throw new InvalidDataException("手机没有开启 DFile 头部加密。");
        }

        if (!settings.SupportsAesGcm)
        {
            throw new InvalidDataException("手机没有声明 AES-GCM 能力。");
        }

        return settings;
    }

    private static void RequireSettings(DfileState state)
    {
        if (state.Settings is null)
        {
            throw new InvalidDataException("手机在文件清单之前没有发送 DFile 参数帧。");
        }
    }

    /// <summary>
    /// 累积一帧文件清单，返回本帧里出现的文件号（要和手机逐帧对账）。
    /// 清单可以拆成多帧，每帧都以总数开头；只有全部到齐后才校验总大小。
    /// </summary>
    private ushort[] AcceptFileList(
        DfileState state, HuaweiDfileHeader header, ReadOnlyMemory<byte> payload, byte[] key, HuaweiStagingArea staging)
    {
        if (header.Session != 0 || header.Flags != 0)
        {
            throw new InvalidDataException("文件清单帧的帧头不符合约定。");
        }

        if (!state.HeaderSeen)
        {
            state.Transaction = header.Transaction;
            state.HeaderSeen = true;
        }
        else if (header.Transaction != state.Transaction)
        {
            throw new InvalidDataException("文件清单帧的事务号前后不一致。");
        }

        List<HuaweiDfileFileEntry> entries = HuaweiDfileFileList.Parse(
            OpenControlPayload(key, header, payload, state.Settings!.SupportsEncryptedHeaders), offer.FileCount);

        var acknowledged = new List<ushort>(entries.Count);
        foreach (HuaweiDfileFileEntry entry in entries)
        {
            if (entry.Id is < 1 || entry.Id > offer.FileCount)
            {
                throw new InvalidDataException($"文件号 {entry.Id} 超出接收清单的范围。");
            }

            string safeName = HuaweiStagingArea.Sanitize(entry.Name);
            if (state.Files.TryGetValue(entry.Id, out HuaweiStagedFile? existing))
            {
                if (existing.Size != entry.Size || !string.Equals(existing.SafeName, safeName, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"文件号 {entry.Id} 的清单项前后矛盾。");
                }

                acknowledged.Add(entry.Id);
                continue;
            }

            HuaweiStagedFile file = staging.Register(entry.Id, entry.Size, safeName);
            state.Files[entry.Id] = file;
            state.DeclaredBytes += entry.Size;
            if (state.DeclaredBytes > offer.TotalBytes)
            {
                throw new InvalidDataException("文件清单宣告的总大小超过了接收清单。");
            }

            if (entry.Size == 0)
            {
                file.Complete = true;
                staging.CompleteFile(file);
            }

            acknowledged.Add(entry.Id);
        }

        if (state.Files.Count == offer.FileCount && state.DeclaredBytes != offer.TotalBytes)
        {
            throw new InvalidDataException(
                $"文件清单总大小 {state.DeclaredBytes} 与接收清单的 {offer.TotalBytes} 不一致。");
        }

        return acknowledged.ToArray();
    }

    private static void AcceptDataChunk(
        DfileState state, HuaweiDfileHeader header, HuaweiDataChunk chunk, HuaweiStagingArea staging, byte[] scratch)
    {
        if (!state.Files.TryGetValue(chunk.FileId, out HuaweiStagedFile? file))
        {
            throw new InvalidDataException($"数据块引用了未知的文件号 {chunk.FileId}。");
        }

        if (file.Complete)
        {
            throw new InvalidDataException($"文件号 {chunk.FileId} 已经收完，却又收到了数据块。");
        }

        if (chunk.Sequence != file.NextSequence)
        {
            throw new InvalidDataException(
                $"文件号 {chunk.FileId} 的数据块序号是 {chunk.Sequence}，期望 {file.NextSequence}。");
        }

        if (chunk.Length <= 0)
        {
            throw new InvalidDataException($"文件号 {chunk.FileId} 的数据块没有内容。");
        }

        if (file.Received + chunk.Length > file.Size)
        {
            throw new InvalidDataException($"文件号 {chunk.FileId} 收到的内容超过了宣告的大小。");
        }

        bool last = file.Received + chunk.Length == file.Size;
        byte expected = last
            ? HuaweiDfileFrame.DataFlagLast
            : file.Received == 0 ? HuaweiDfileFrame.DataFlagFirst : HuaweiDfileFrame.DataFlagMiddle;
        if (header.Flags != expected)
        {
            throw new InvalidDataException($"文件号 {chunk.FileId} 的数据块边界标记与位置不符。");
        }

        staging.Write(file, scratch, chunk.Offset, chunk.Length);
        file.Received += chunk.Length;
        file.NextSequence++;
        if (last)
        {
            file.Complete = true;
            staging.CompleteFile(file);
        }
    }

    private bool AllFilesComplete(DfileState state) =>
        state.Files.Count == offer.FileCount &&
        state.Files.Count > 0 &&
        state.Files.Values.All(file => file.Complete);

    private async Task SendDoneAsync(
        HuaweiDfileConnection connection, DfileState state, byte[] key, CancellationToken token)
    {
        ushort[] ids = state.Files.Keys.OrderBy(id => id).Select(id => (ushort)id).ToArray();
        for (int start = 0; start < ids.Length; start += 7000)
        {
            int count = Math.Min(7000, ids.Length - start);
            await connection.WriteAsync(
                SealControl(key, HuaweiDfileFrame.KindDone, state.Transaction, BuildIdList(ids, start, count)),
                token).ConfigureAwait(false);
        }

        state.DoneSent = true;
    }

    private static byte[] BuildIdList(ushort[] ids, int start, int count)
    {
        byte[] payload = new byte[count * 2];
        for (int index = 0; index < count; index++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(index * 2), ids[start + index]);
        }

        return payload;
    }

    private static byte[] SealControl(byte[] key, byte kind, ushort transaction, byte[] payload) =>
        HuaweiDfileCipher.SealControl(
            key, new HuaweiDfileHeader(kind, 0, 0, transaction, (ushort)payload.Length), payload);

    private static byte[] OpenControlPayload(
        byte[] key, HuaweiDfileHeader header, ReadOnlyMemory<byte> payload, bool encrypted) =>
        encrypted ? HuaweiDfileCipher.OpenControl(key, header, payload.Span) : payload.ToArray();

    private static int ReadResetCode(ReadOnlyMemory<byte> payload) =>
        payload.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(payload.Span) : -1;

    // ── 会话帧与通道帧 ──────────────────────────────────────────────────────

    private async Task SendApplicationAsync(byte[] body, CancellationToken token)
    {
        ulong sequence = (ulong)Interlocked.Increment(ref outboundSequence);
        byte[] frame = HuaweiProtocol.BuildFrame(
            HuaweiProtocol.ModuleEnvelope, sequence, HuaweiProtocol.CommandRequest, SealApplication(body));
        await control.WriteAsync(frame, token).ConfigureAwait(false);
    }

    private byte[] SealApplication(ReadOnlySpan<byte> body)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(16);
        byte[] sealedBody = HuaweiGcm.Encrypt(sessionKey, nonce, body);
        return HuaweiProtocol.BuildEnvelope(
            fingerprint, HuaweiProtocol.SecurityAes, HuaweiProtocol.Tlv(1, nonce), sealedBody);
    }

    private byte[] OpenApplication(byte[] payload, string what)
    {
        HuaweiProtocol.Envelope envelope;
        ReadOnlySpan<byte> metadata;
        try
        {
            envelope = HuaweiProtocol.ParseEnvelope(payload, out metadata);
        }
        catch (FormatException error)
        {
            throw new InvalidDataException($"{what}的信封格式不对。", error);
        }

        if (envelope.SecurityMode != HuaweiProtocol.SecurityAes)
        {
            throw new InvalidDataException($"{what}不是加密信封（安全模式 {envelope.SecurityMode}）。");
        }

        if (metadata.IsEmpty)
        {
            throw new InvalidDataException($"{what}的信封缺少 nonce。");
        }

        ReadOnlySpan<byte> nonce = HuaweiProtocol.UnwrapTlv(metadata, 1);
        try
        {
            return HuaweiGcm.Decrypt(sessionKey, nonce, envelope.Body);
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException($"{what}的认证标签校验失败。", error);
        }
    }

    private async Task SendChannelAsync(
        uint type, int module, ulong sequence, int flags, byte[] body, CancellationToken token)
    {
        byte[] inner = SealChannelInner(sessionKey, type, module, sequence, flags, body);
        byte[] frame = HuaweiProtocol.BuildFrame(ChannelModule, 0, HuaweiProtocol.CommandRequest, inner);
        await control.WriteAsync(frame, token).ConfigureAwait(false);
    }

    private static byte[] SealChannelInner(
        byte[] key, uint type, int module, ulong sequence, int flags, ReadOnlySpan<byte> body)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] ciphertext = new byte[body.Length + 16];
        using (AesGcm aes = new(key, 16))
        {
            aes.Encrypt(nonce, body, ciphertext.AsSpan(0, body.Length), ciphertext.AsSpan(body.Length, 16));
        }

        byte[] frame = new byte[HuaweiProtocol.HeaderBytes + 12 + ciphertext.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, type);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), module);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8), sequence);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(16), flags);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(20), 12 + ciphertext.Length);
        nonce.CopyTo(frame, HuaweiProtocol.HeaderBytes);
        ciphertext.CopyTo(frame, HuaweiProtocol.HeaderBytes + 12);
        return frame;
    }

    private static byte[] SealByteFrame(byte[] key, uint sequence, uint flags, ReadOnlySpan<byte> body)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] ciphertext = new byte[body.Length + 16];
        using (AesGcm aes = new(key, 16))
        {
            aes.Encrypt(nonce, body, ciphertext.AsSpan(0, body.Length), ciphertext.AsSpan(body.Length, 16));
        }

        byte[] frame = new byte[16 + 12 + ciphertext.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, HuaweiProtocol.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), (uint)(12 + ciphertext.Length));
        nonce.CopyTo(frame, 16);
        ciphertext.CopyTo(frame, 28);
        return frame;
    }

    private ChannelMessage OpenChannelMessage(byte[] payload)
    {
        if (payload.Length < HuaweiProtocol.HeaderBytes + 28)
        {
            throw new InvalidDataException("通道帧太短。");
        }

        uint type = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        int module = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4));
        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(8));
        int flags = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(20));
        if (length != payload.Length - HuaweiProtocol.HeaderBytes)
        {
            throw new InvalidDataException("通道帧的内层长度与声明不符。");
        }

        return new ChannelMessage(type, module, sequence, flags, DecryptBody(sessionKey, payload, HuaweiProtocol.HeaderBytes, length));
    }

    /// <summary>
    /// 通道帧的加密体是「12 字节 nonce + 密文 + 16 字节标签」，nonce 在前面。
    /// 控制通道用会话密钥，预览通道用手机在握手里给出的另一把密钥，所以密钥要显式传。
    /// </summary>
    private static byte[] DecryptBody(byte[] key, byte[] frame) => DecryptBody(key, frame, 0, frame.Length);

    private static byte[] DecryptBody(byte[] key, byte[] frame, int offset, int length)
    {
        if (length < 28)
        {
            throw new InvalidDataException("通道帧的加密体太短。");
        }

        ReadOnlySpan<byte> nonce = frame.AsSpan(offset, 12);
        ReadOnlySpan<byte> sealedData = frame.AsSpan(offset + 12, length - 12);
        byte[] plain = new byte[sealedData.Length - 16];
        using (AesGcm aes = new(key, 16))
        {
            aes.Decrypt(nonce, sealedData[..^16], sealedData[^16..], plain);
        }

        return plain;
    }

    // ── 读取辅助 ────────────────────────────────────────────────────────────

    private async Task<HuaweiProtocol.Frame?> ReadControlFrameAsync(CancellationToken token)
    {
        if (!await reader.ReadExactAsync(headerBuffer, token).ConfigureAwait(false))
        {
            return null;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(headerBuffer);
        if (magic != HuaweiProtocol.Magic)
        {
            throw new InvalidDataException($"会话帧魔数不符：0x{magic:X8}。");
        }

        int module = BinaryPrimitives.ReadInt32LittleEndian(headerBuffer.AsSpan(4));
        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(headerBuffer.AsSpan(8));
        int command = BinaryPrimitives.ReadInt32LittleEndian(headerBuffer.AsSpan(16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(headerBuffer.AsSpan(20));
        if (length is < 0 or > HuaweiProtocol.MaxPayloadBytes)
        {
            throw new InvalidDataException($"会话帧长度不合理：{length}。");
        }

        byte[] payload = new byte[length];
        if (length > 0 && !await reader.ReadExactAsync(payload, token).ConfigureAwait(false))
        {
            throw new EndOfStreamException("会话帧载荷被截断。");
        }

        return new HuaweiProtocol.Frame(module, sequence, command, payload);
    }

    /// <summary>文件流动期间盯着控制通道，只关心中断/取消；其余帧一律丢弃。</summary>
    private async Task WatchControlAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                HuaweiProtocol.Frame? frame = await ReadControlFrameAsync(token).ConfigureAwait(false);
                if (frame is null || frame.Module != HuaweiProtocol.ModuleEnvelope)
                {
                    return;
                }

                ResetIdle();
                byte[] body = OpenApplication(frame.Payload, "控制命令");
                foreach ((int tag, byte[] value) in ParseTlvList(body))
                {
                    if (tag != 1)
                    {
                        continue;
                    }

                    foreach ((int fieldTag, byte[] field) in ParseTlvList(value))
                    {
                        string text = Encoding.ASCII.GetString(field);
                        if (fieldTag == 1 && text is "user_reject" or "senderCancel" or "receiverCancel")
                        {
                            phoneCancelled = true;
                            idle?.Cancel();
                            return;
                        }
                    }
                }
            }
        }
        catch (Exception) when (!callerToken.IsCancellationRequested)
        {
            // 控制通道在数据阶段关闭是正常的：文件通道还在继续。
        }
    }

    private void ResetIdle()
    {
        try
        {
            idle?.CancelAfter(IdleTimeout);
        }
        catch (ObjectDisposedException)
        {
            // 收尾阶段已经在关通道，不必再重置。
        }
    }

    private TcpListener CreateListener(out int port)
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(advertiseAddress, 0);
            listener.Start(1);
        }
        catch (SocketException) when (!advertiseAddress.Equals(IPAddress.Any))
        {
            // 地址刚刚失效（切换网络）时退回通配地址：端口仍然可用，宣告的地址不变。
            listener = new TcpListener(IPAddress.Any, 0);
            listener.Start(1);
        }

        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        onPortNeeded?.Invoke(port);
        return listener;
    }

    private async Task<TcpClient> AcceptAsync(TcpListener listener, string label, CancellationToken token)
    {
        TcpClient client;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(AcceptTimeout);
            client = await listener.AcceptTcpClientAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"等待手机连接{label}超时。");
        }
        finally
        {
            listener.Stop();
        }

        if (peerAddress is not null && client.Client.RemoteEndPoint is IPEndPoint remote &&
            !Normalize(remote.Address).Equals(Normalize(peerAddress)))
        {
            client.Dispose();
            throw new InvalidDataException($"连上{label}的地址与当前会话的手机地址不一致。");
        }

        client.NoDelay = true;
        return client;
    }

    private void FailByteChannel(Task finished)
    {
        if (!finished.IsFaulted)
        {
            return;
        }

        Exception? error = finished.Exception?.GetBaseException();
        if (error is OperationCanceledException)
        {
            return;
        }

        byteChannelFailure ??= error;
        idle?.Cancel();
    }

    private static async Task DrainAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 收尾只负责让后台任务停止，任何异常都不该覆盖真正的失败原因。
        }
    }

    // ── 小工具 ──────────────────────────────────────────────────────────────

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static byte[] ResolveFingerprint(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint))
        {
            return Encoding.ASCII.GetBytes(new string('0', HuaweiProtocol.FingerprintChars));
        }

        if (fingerprint.Length != HuaweiProtocol.FingerprintChars)
        {
            throw new ArgumentException($"设备指纹必须是 {HuaweiProtocol.FingerprintChars} 个十六进制字符。", nameof(fingerprint));
        }

        return Encoding.ASCII.GetBytes(fingerprint);
    }

    /// <summary>
    /// 手机只把 DEVICE_ID / META_NODE_ID 当标识回显。调用方没给真实 NodeId 时，
    /// 用会话密钥派生一个 64 位十六进制的值：会话内稳定、跨会话不可关联。
    /// </summary>
    private static string ResolveNodeId(string? nodeId, byte[] sessionKey)
    {
        if (!string.IsNullOrEmpty(nodeId))
        {
            return nodeId;
        }

        return Convert.ToHexString(SHA256.HashData(sessionKey));
    }

    private static byte[] EncodeJson(Dictionary<string, object> fields) =>
        HuaweiProtocol.EncodeJsonPayload(JsonSerializer.Serialize(fields));

    private static JsonDocument ParseJson(byte[] body, string what)
    {
        string text = HuaweiProtocol.DecodeJsonPayload(body);
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"{what}的 JSON 无法解析。", error);
        }
    }

    private static int RequireInt32(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || !value.TryGetInt32(out int result))
        {
            throw new InvalidDataException($"通道帧缺少整数域 {name}。");
        }

        return result;
    }

    private static byte[] ReadSessionKey(JsonElement root)
    {
        if (!root.TryGetProperty("SESSION_KEY", out JsonElement value) || value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("通道帧缺少 SESSION_KEY。");
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(value.GetString() ?? string.Empty);
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("通道帧的 SESSION_KEY 不是合法 base64。", error);
        }

        if (key.Length != 32)
        {
            throw new InvalidDataException("通道帧的 SESSION_KEY 不是 32 字节。");
        }

        return key;
    }

    private static byte[] Combine(params byte[][] parts)
    {
        int total = parts.Sum(part => part.Length);
        byte[] result = new byte[total];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    private static List<(int Tag, byte[] Value)> ParseTlvList(ReadOnlySpan<byte> data, int limit = 64)
    {
        var items = new List<(int Tag, byte[] Value)>();
        try
        {
            int offset = 0;
            while (offset < data.Length)
            {
                if (items.Count >= limit)
                {
                    throw new InvalidDataException("TLV 字段过多。");
                }

                int tag = HuaweiProtocol.ReadVarint(data, ref offset);
                int length = HuaweiProtocol.ReadVarint(data, ref offset);
                if (length > data.Length - offset)
                {
                    throw new InvalidDataException("TLV 字段被截断。");
                }

                items.Add((tag, data.Slice(offset, length).ToArray()));
                offset += length;
            }
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("TLV 字段格式不对。", error);
        }

        return items;
    }

    private readonly record struct ChannelMessage(uint Type, int Module, ulong Sequence, int Flags, byte[] Body);

    /// <summary>一次文件通道传输中需要跨帧记住的东西。</summary>
    private sealed class DfileState
    {
        public HuaweiDfileSettings? Settings { get; set; }
        public bool HeaderSeen { get; set; }
        public ushort Transaction { get; set; }
        public long DeclaredBytes { get; set; }
        public bool DoneSent { get; set; }

        public Dictionary<int, HuaweiStagedFile> Files { get; } = new();
    }
}

/// <summary>暂存区里的一个文件：先写工作目录，收完才搬进暂存目录。</summary>
internal sealed class HuaweiStagedFile
{
    public required ushort Id { get; init; }
    public required long Size { get; init; }
    public required string SafeName { get; init; }
    public required string PartPath { get; init; }
    public long Received { get; set; }
    public uint NextSequence { get; set; }
    public bool Complete { get; set; }
}

/// <summary>
/// 暂存目录的写入与发布。
///
/// 收到的内容从来不直接写进用户目录：先落在工作子目录里，整个文件收完、大小核对无误，
/// 才换名搬进暂存目录。任何一步失败都把这一批的全部痕迹清掉，用户不会看到半截文件
/// 或一个名字被占用的空壳。
/// </summary>
internal sealed class HuaweiStagingArea
{
    private const int MaxOpenStreams = 16;
    private const int ReportStepBytes = 64 * 1024;

    private static readonly char[] InvalidNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly HuaweiOffer offer;
    private readonly Action<long, long>? progress;
    private readonly string stagingDirectory;
    private readonly string workDirectory;
    private readonly Dictionary<int, FileStream> openStreams = new();
    private readonly Queue<int> openOrder = new();
    private readonly List<string> published = new();
    private readonly HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);
    private long received;
    private long reported;
    private bool disposed;

    public HuaweiStagingArea(HuaweiOffer offer, string stagingDirectory, Action<long, long>? progress)
    {
        this.offer = offer;
        this.progress = progress;
        this.stagingDirectory = stagingDirectory;
        workDirectory = Path.Combine(stagingDirectory, ".dfile-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(workDirectory);
        EnsureFreeSpace();
    }

    /// <summary>登记一个文件并占住工作目录里的位置；同名、非法名都在这里变成安全名字。</summary>
    public HuaweiStagedFile Register(ushort id, long size, string safeName)
    {
        string partPath = Path.Combine(workDirectory, id.ToString(CultureInfo.InvariantCulture));
        using (new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None))
        {
            // 先落一个空文件：既确认目录可写，也把名字占住。
        }

        return new HuaweiStagedFile { Id = id, Size = size, SafeName = safeName, PartPath = partPath };
    }

    public void Write(HuaweiStagedFile file, byte[] buffer, int offset, int length)
    {
        FileStream stream = GetStream(file);
        stream.Write(buffer, offset, length);
        received += length;
        Report(false);
    }

    /// <summary>文件收满后搬进暂存目录：先落盘再换名，换名失败会一直换序号。</summary>
    public void CompleteFile(HuaweiStagedFile file)
    {
        if (file.Received != file.Size)
        {
            throw new InvalidDataException($"文件号 {file.Id} 收到 {file.Received} 字节，与宣告的 {file.Size} 字节不符。");
        }

        CloseStream(file, flushToDisk: true);
        string target = Place(file);
        published.Add(target);
        Report(true);
    }

    public IReadOnlyList<string> Finish()
    {
        CloseAll();
        DeleteWorkDirectory();
        disposed = true;
        return published.ToArray();
    }

    public void Abort()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        CloseAll();
        DeleteWorkDirectory();
        foreach (string path in published)
        {
            TryDelete(path);
        }

        published.Clear();
    }

    public void ReportFinal() => Report(true);

    private FileStream GetStream(HuaweiStagedFile file)
    {
        if (openStreams.TryGetValue(file.Id, out FileStream? existing))
        {
            return existing;
        }

        while (openStreams.Count >= MaxOpenStreams && openOrder.Count > 0)
        {
            int oldest = openOrder.Dequeue();
            if (openStreams.Remove(oldest, out FileStream? stream))
            {
                stream.Dispose();
            }
        }

        var opened = new FileStream(
            file.PartPath, FileMode.Append, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
        openStreams[file.Id] = opened;
        openOrder.Enqueue(file.Id);
        return opened;
    }

    private void CloseStream(HuaweiStagedFile file, bool flushToDisk)
    {
        if (!openStreams.Remove(file.Id, out FileStream? stream))
        {
            return;
        }

        if (flushToDisk)
        {
            stream.Flush(flushToDisk: true);
        }

        stream.Dispose();
    }

    private void CloseAll()
    {
        foreach (FileStream stream in openStreams.Values)
        {
            try
            {
                stream.Dispose();
            }
            catch (IOException)
            {
                // 关闭失败不影响后续清理。
            }
        }

        openStreams.Clear();
        openOrder.Clear();
    }

    /// <summary>
    /// 换名时要同时躲开「这一批里已经用过的名字」和「暂存目录里已有的文件」。
    /// 后者只能用非覆盖换名来原子地确认，先查存在性再换名会留下竞态窗口。
    /// </summary>
    private string Place(HuaweiStagedFile file)
    {
        string stem = Path.GetFileNameWithoutExtension(file.SafeName);
        string extension = Path.GetExtension(file.SafeName);
        for (int attempt = 0; attempt < 10000; attempt++)
        {
            string candidate = attempt == 0 ? file.SafeName : $"{stem} ({attempt}){extension}";
            if (usedNames.Contains(candidate))
            {
                continue;
            }

            string target = Path.Combine(stagingDirectory, candidate);
            if (File.Exists(target))
            {
                continue;
            }

            try
            {
                File.Move(file.PartPath, target);
                usedNames.Add(candidate);
                return target;
            }
            catch (IOException) when (File.Exists(target))
            {
                // 刚被别的进程占了这个名字，换下一个序号。
            }
        }

        throw new IOException($"暂存目录里同名文件过多：{file.SafeName}");
    }

    private void DeleteWorkDirectory()
    {
        try
        {
            if (Directory.Exists(workDirectory))
            {
                Directory.Delete(workDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 工作目录残留不影响用户拿到文件，交给系统清理。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void EnsureFreeSpace()
    {
        long available;
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(stagingDirectory)) ?? string.Empty;
            if (root.Length == 0)
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return;
            }

            available = drive.AvailableFreeSpace;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            // 拿不到容量就不拦：真正的写失败会带着明确的异常返回给调用方。
            return;
        }

        long required = offer.TotalBytes + (16L << 20);
        if (available < required)
        {
            throw new IOException(
                $"暂存目录所在磁盘空间不足：需要 {required} 字节，可用 {available} 字节。");
        }
    }

    private void Report(bool force)
    {
        if (progress is null)
        {
            return;
        }

        long total = offer.TotalBytes;
        if (!force && received - reported < ReportStepBytes && received != total)
        {
            return;
        }

        reported = received;
        try
        {
            progress(received, total);
        }
        catch (Exception)
        {
            // 进度只是显示：回调自己抛异常不该把已经收好的文件删掉。
        }
    }

    /// <summary>
    /// 把手机给的名字变成安全的单段文件名。
    ///
    /// 手机可能发来绝对路径、<c>..\..\</c>、Windows 保留设备名，或者带冒号的名字。
    /// 这里只保留最后一段、剔掉分隔符与控制字符、去掉 Windows 会静默裁剪的尾随点，
    /// 再给保留名加前缀——任何一步都不允许名字跳出目标目录。
    /// </summary>
    internal static string Sanitize(string raw)
    {
        int cut = raw.LastIndexOfAny(['/', '\\']);
        string name = cut >= 0 ? raw[(cut + 1)..] : raw;

        var builder = new StringBuilder(name.Length);
        foreach (char current in name)
        {
            if (char.IsControl(current) || Array.IndexOf(InvalidNameChars, current) >= 0)
            {
                continue;
            }

            builder.Append(current);
        }

        string cleaned = builder.ToString().Normalize(NormalizationForm.FormC).Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0 || cleaned is "." or "..")
        {
            return "file";
        }

        cleaned = Truncate(cleaned, 120);
        string stem = Path.GetFileNameWithoutExtension(cleaned);
        if (ReservedNames.Contains(stem))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }

    private static string Truncate(string name, int limit)
    {
        if (name.Length <= limit)
        {
            return name;
        }

        string extension = Path.GetExtension(name);
        if (extension.Length > 16)
        {
            extension = extension[..16];
        }

        int stemLength = Math.Max(1, limit - extension.Length);
        string stem = name[..stemLength];
        if (stem.Length > 0 && char.IsHighSurrogate(stem[^1]))
        {
            stem = stem[..^1];
        }

        return stem + extension;
    }
}
