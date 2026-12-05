using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NextShare.Core.Protocol;
using NextShare.Core.Security;

namespace NextShare.Core.Networking;

public sealed class PairingServer : IAsyncDisposable
{
    public const int DefaultPort = 47653;
    private const string PairingSession = "pairing";
    private const int MaxPinAttempts = 5;
    private static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(5);

    private readonly EphemeralServerCertificate certificate;
    private readonly PairingGrantStore pairingGrantStore;
    private readonly UdpDiscoveryService discoveryService;
    /// <summary>在途的范围请求：key = (传输号, 文件序号, 起始偏移)，对端回 fileChunk 时据此唤醒。</summary>
    private readonly Dictionary<(uint TransferId, int FileIndex, long Offset), TaskCompletionSource<ReadOnlyMemory<byte>>> pendingRanges = [];
    private readonly object rangeGate = new();
    /// <summary>单个范围请求的重试次数与等待上限：一次抖动不该让整次粘贴作废。</summary>
    // 大文件传输里一次抖动不该作废：3.8 GB 的传输在第 12% 处因三次超时中止过。
    // 8 次 × 3 秒 ≈ 24 秒的容忍窗口，期间任何一次回应都能续上。
    private const int RangeAttempts = 8;
    private static readonly TimeSpan RangeTimeout = TimeSpan.FromSeconds(3);
    private string? pairingCredential;
    private readonly ConcurrentDictionary<uint, long> pendingProbes = new();
    private readonly ConcurrentDictionary<uint, PendingInputAck> pendingInputAcks = new();
    private sealed record PendingInputAck(long StartedAt,
        TaskCompletionSource<InputAcknowledgement>? Completion = null);
    private readonly ConcurrentDictionary<IPAddress, int> failedPinAttempts = new();
    private readonly object sync = new();
    private TcpListener? listener;
    private CancellationTokenSource? lifetime;
    private Task? acceptTask;
    private SecureSession? session;
    private int port = DefaultPort;
    private uint nextProbeId;
    private uint nextInputEventId;
    // 随机起点：对端的传输号也在自己的进程内计数，两端各自重启后都从 1 开始会撞车。
    private uint nextTransferId = (uint)Random.Shared.Next(1, 1_000_000);
    /// <summary>最近一次向对端发送输入的时间戳：用于让文件传输给交互让路。</summary>
    private long lastInputAt;
    private int stopped = 1;
    private string pinCode = PairingPin.GenerateCode();
    private DateTimeOffset pinExpiresAt = DateTimeOffset.UtcNow.Add(PinLifetime);

    public PairingServer(PairingGrantStore? grantStore = null)
    {
        certificate = EphemeralServerCertificate.Create();
        pairingGrantStore = grantStore ?? new PairingGrantStore();
        pairingCredential = pairingGrantStore.Load(Fingerprint);
        discoveryService = new UdpDiscoveryService(() =>
            new DiscoveryAnnouncement(Environment.MachineName, Port, Fingerprint));
    }

    /// <summary>对端声明了可取的剪贴板文件；此时没有任何数据传输。</summary>
    public event Action<FileAnnouncement>? FilesAnnounced;

    /// <summary>传输进度（transferId, 已发送字节, 总字节）。</summary>
    public event Action<uint, long, long>? FileTransferProgress;

    /// <summary>已声明但尚未被取走的出站文件：transferId → 本地路径。</summary>
    private readonly ConcurrentDictionary<uint, IReadOnlyList<(string Path, string Name)>> pendingOutbound = new();

    /// <summary>对端已声明、本端尚未取走的清单。</summary>
    private readonly ConcurrentDictionary<uint, IReadOnlyList<FileTransferFile>> pendingInbound = new();

    public string CertificatePem => certificate.Pem;
    public bool IsIdentityPersistent => certificate.IsPersistent;
    public string Fingerprint => certificate.Fingerprint;
    public string PinCode => pinCode;
    public DateTimeOffset PinExpiresAt => pinExpiresAt;
    public int Port => port;
    public bool IsRunning => stopped == 0;

    public event Action<string>? StatusChanged;
    public event Action<uint, double>? SyntheticAcknowledged;
    public event Action<uint, int, double>? InputAcknowledged;
    public event Action<bool>? ConnectionChanged;
    public event Action<RemoteDisplayInfo>? DisplayInfoReceived;
    public event Action<string>? ClipboardReceived;
    public event Func<ProtocolMessage, int>? RemoteInputReceived;

    public void Start(int requestedPort = DefaultPort)
    {
        lock (sync)
        {
            if (IsRunning)
            {
                return;
            }

            listener = new TcpListener(IPAddress.Any, requestedPort);
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            lifetime = new CancellationTokenSource();
            Interlocked.Exchange(ref stopped, 0);
            acceptTask = Task.Run(() => AcceptLoopAsync(lifetime.Token));
        }

        try
        {
            discoveryService.Start();
        }
        catch
        {
            StopAsync().GetAwaiter().GetResult();
            throw;
        }
        StatusChanged?.Invoke($"TLS 端口 {port}，UDP 发现端口 {DiscoveryProtocol.DefaultPort}；首次配对请输入 6 位 PIN。");
    }

    public void RegeneratePin()
    {
        lock (sync)
        {
            pinCode = PairingPin.GenerateCode();
            pinExpiresAt = DateTimeOffset.UtcNow.Add(PinLifetime);
            failedPinAttempts.Clear();
        }

        StatusChanged?.Invoke("已生成新的 6 位 PIN，有效期 5 分钟。");
    }

    public async Task<uint> SendSyntheticAsync(CancellationToken cancellationToken = default)
    {
        SecureSession current = GetConnectedSession();
        uint probeId = Interlocked.Increment(ref nextProbeId);
        pendingProbes[probeId] = Stopwatch.GetTimestamp();
        try
        {
            await current.SendSyntheticAsync(probeId, cancellationToken).ConfigureAwait(false);
            return probeId;
        }
        catch
        {
            pendingProbes.TryRemove(probeId, out _);
            throw;
        }
    }

    public Task SendClipboardAsync(string text, CancellationToken cancellationToken = default)
    {
        return GetConnectedSession().SendMessageAsync(ProtocolMessageTypes.Clipboard, ClipboardText.Encode(text),
            cancellationToken);
    }

    /// <summary>
    /// 把本机剪贴板里的文件登记为"可取"，只发清单，不传任何数据。
    /// 真正的传输要等对端发 fileRequest —— 用户只是本地复制、并不打算跨设备粘贴时，
    /// 不应该消耗带宽，也不应该在对端留下文件。
    /// </summary>
    public async Task AnnounceFilesAsync(IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            return;
        }

        SecureSession current = GetConnectedSession();
        uint transferId = Interlocked.Increment(ref nextTransferId);
        // 目录会被展开成文件清单，名称保留相对路径，对端据此还原结构。
        var entries = new List<(string Path, string Name)>();
        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                string root = new DirectoryInfo(path).Name;
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(path, file).Replace('\\', '/');
                    entries.Add((file, $"{root}/{relative}"));
                }

                continue;
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new FileTransferException("file_missing");
            }

            entries.Add((info.FullName, info.Name));
        }

        if (entries.Count == 0 || entries.Count > new FileTransferLimits().MaxFiles)
        {
            throw new FileTransferException("invalid_file_list");
        }

        var files = entries.Select(entry => new FileTransferFile(entry.Name,
            new FileInfo(entry.Path).Length)).ToArray();

        pendingOutbound[transferId] = entries;
        await current.SendMessageAsync(ProtocolMessageTypes.FileOffer, new
        {
            transferId,
            files = files.Select(file => new { name = file.Name, size = file.Size }).ToArray()
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 打开对端某个文件的按需读取流。第一次 Read 才发范围请求，因此"只是复制"零传输。
    /// 每次只取一块，内存占用与文件大小无关——不会再出现"先整体落盘再抄一遍"。
    /// </summary>
    public Stream OpenReceivedFile(uint transferId, int fileIndex, long size)
    {
        return new RemoteRangeStream(size,
            (offset, length) => RequestRangeAsync(transferId, fileIndex, offset, length),
            () => Stopwatch.GetElapsedTime(Interlocked.Read(ref lastInputAt))
                < TimeSpan.FromMilliseconds(200));
    }

    /// <summary>
    /// 向对端索取某个范围，等待对应的 fileChunk 回来。
    /// 超时后重发同一请求（对端重复应答是无害的：只有第一个能匹配到等待者），
    /// 连续失败才报错——避免一次网络抖动就把整次粘贴作废。
    /// </summary>
    public async Task<ReadOnlyMemory<byte>> RequestRangeAsync(uint transferId, int fileIndex, long offset,
        int length, CancellationToken cancellationToken = default)
    {
        (uint TransferId, int FileIndex, long Offset) key = (transferId, fileIndex, offset);
        var completion = new TaskCompletionSource<ReadOnlyMemory<byte>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (rangeGate)
        {
            pendingRanges[key] = completion;
        }

        for (int attempt = 1; attempt <= RangeAttempts; attempt++)
        {
            try
            {
                await GetConnectedSession().SendMessageAsync(ProtocolMessageTypes.FileRequest, new
                {
                    transferId,
                    fileIndex,
                    offset,
                    length
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                lock (rangeGate)
                {
                    pendingRanges.Remove(key);
                }

                completion.TrySetException(exception);
                break;
            }

            Task finished = await Task.WhenAny(completion.Task,
                Task.Delay(RangeTimeout, cancellationToken)).ConfigureAwait(false);
            if (finished == completion.Task)
            {
                return await completion.Task.ConfigureAwait(false);
            }

            // 退避后重发，避免与对端的拥塞叠加。
            await Task.Delay(Math.Min(1000, 100 * attempt), cancellationToken).ConfigureAwait(false);
        }

        lock (rangeGate)
        {
            pendingRanges.Remove(key);
        }

        if (!completion.Task.IsCompleted)
        {
            completion.TrySetException(new FileTransferException($"range_timeout@{offset}"));
        }

        return await completion.Task.ConfigureAwait(false);
    }

    public Task<InputAcknowledgement> SendKeyAsync(int hidKey, int action, CancellationToken cancellationToken = default)
    {
        // 键鼠帧走二进制：JSON 每条要序列化+解析，输入是热路径，省掉这层开销。
        return SendBinaryInputAsync(ProtocolCodec.InputKind.Key, silent: false,
            eventId => ProtocolCodec.EncodeKeyInput(eventId, false, hidKey, (byte)action),
            cancellationToken);
    }

    /// <summary>输入事件走二进制帧：[标记][类型][eventId][silent][载荷]。</summary>
    private async Task<InputAcknowledgement> SendBinaryInputAsync(byte kind, bool silent,
        Func<uint, byte[]> buildFrame, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref lastInputAt, Stopwatch.GetTimestamp());
        SecureSession current = GetConnectedSession();
        uint eventId = Interlocked.Increment(ref nextInputEventId);
        var completion = new TaskCompletionSource<InputAcknowledgement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pendingInputAcks[eventId] = new PendingInputAck(Stopwatch.GetTimestamp(), completion);
        try
        {
            await current.SendRawBinaryAsync(buildFrame(eventId), cancellationToken).ConfigureAwait(false);
            if (silent)
            {
                return new InputAcknowledgement(eventId, 0, 0);
            }

            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            pendingInputAcks.TryRemove(eventId, out _);
        }
    }

    public Task<InputAcknowledgement> SendMouseMoveAsync(double deltaX, double deltaY,
        CancellationToken cancellationToken = default)
    {
        return SendBinaryInputAsync(ProtocolCodec.InputKind.MouseMove, silent: false,
            eventId => ProtocolCodec.EncodeMouseMoveInput(eventId, false,
                (int)Math.Round(deltaX), (int)Math.Round(deltaY)),
            cancellationToken);
    }

    /// <summary>
    /// 鼠标移动只发不等回执。
    ///
    /// 移动是连续流，逐条 await ack 意味着每个原始事件都要占一个挂起任务和一次往返；
    /// 高回报率鼠标每秒上千次，任务队列会越堆越长，表现就是远程光标明显滞后。
    /// 位移已经在上游按 8ms 合并过，这里再配 fire-and-forget，链路只需要承担约 125 帧/秒。
    /// </summary>
    public void QueueMouseMove(double deltaX, double deltaY)
    {
        if (GetConnectedSessionOrNull() is not { } current)
        {
            return;
        }

        Interlocked.Exchange(ref lastInputAt, Stopwatch.GetTimestamp());

        uint eventId = Interlocked.Increment(ref nextInputEventId);
        _ = SendWithoutAckAsync(current, ProtocolCodec.EncodeMouseMoveInput(eventId, true,
            (int)Math.Round(deltaX), (int)Math.Round(deltaY)));
    }

    private static async Task SendWithoutAckAsync(SecureSession current, byte[] frame)
    {
        try
        {
            await current.SendRawBinaryAsync(frame).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 会话真的断了会由 Closed 事件统一收尾；单帧位移丢失不值得中断控制。
        }
    }

    public Task<InputAcknowledgement> SendMouseNormalizedAsync(double xRatio, double yRatio,
        CancellationToken cancellationToken = default)
    {
        return SendInputEventAsync(ProtocolMessageTypes.MouseNormalized,
            eventId => new { eventId, xRatio, yRatio }, cancellationToken);
    }

    public Task<InputAcknowledgement> SendMouseButtonAsync(int button, int action,
        CancellationToken cancellationToken = default)
    {
        return SendBinaryInputAsync(ProtocolCodec.InputKind.MouseButton, silent: false,
            eventId => ProtocolCodec.EncodeMouseButtonInput(eventId, false, button, (byte)action),
            cancellationToken);
    }

    public Task<InputAcknowledgement> SendMouseWheelAsync(double deltaX, double deltaY,
        CancellationToken cancellationToken = default)
    {
        return SendBinaryInputAsync(ProtocolCodec.InputKind.MouseWheel, silent: false,
            eventId => ProtocolCodec.EncodeMouseWheelInput(eventId, false,
                (int)Math.Round(deltaX), (int)Math.Round(deltaY)),
            cancellationToken);
    }

    public Task<InputAcknowledgement> SendReleaseAllAsync(CancellationToken cancellationToken = default)
    {
        return SendInputEventAsync(ProtocolMessageTypes.Control,
            eventId => new { eventId, command = "releaseAll" }, cancellationToken);
    }

    private async Task<InputAcknowledgement> SendInputEventAsync(string type, Func<uint, object> createPayload,
        CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref lastInputAt, Stopwatch.GetTimestamp());
        SecureSession current = GetConnectedSession();
        uint eventId = Interlocked.Increment(ref nextInputEventId);
        var completion = new TaskCompletionSource<InputAcknowledgement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pendingInputAcks[eventId] = new PendingInputAck(Stopwatch.GetTimestamp(), completion);
        try
        {
            await current.SendMessageAsync(type, createPayload(eventId), cancellationToken).ConfigureAwait(false);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pendingInputAcks.TryRemove(eventId, out _);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && listener is not null)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                await HandleClientAsync(client, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                StatusChanged?.Invoke($"监听失败：{exception.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        SslStream? tls = null;
        SecureSession? newSession = null;
        try
        {
            if (GetConnectedSessionOrNull() is not null)
            {
                client.Dispose();
                StatusChanged?.Invoke("已拒绝第二个并发客户端。");
                return;
            }

            client.NoDelay = true;
        // 发送缓冲要在吞吐与延迟之间取平衡：
        // 太小（如 64 KiB）会被 缓冲/RTT 卡死，吞吐掉到个位数 MB/s；
        // 太大则交互帧要等整段队列排空。512 KiB 在 20 ms RTT 下允许约 25 MB/s，
        // 队列深度折算成延迟约 20 ms，是目前不新增连接时最合适的折中。
        client.SendBufferSize = 512 * 1024;
            tls = new SslStream(client.GetStream(), false);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate.Certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);

            IPAddress remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.Any;
            await AuthenticatePairingAsync(tls, remoteAddress, cancellationToken).ConfigureAwait(false);

            newSession = new SecureSession(tls, cancellationToken);
            newSession.MessageReceived += OnSessionMessage;
        // 二进制分块直接满足按需读取流，不再经 JSON/base64。
        newSession.BinaryChunkReceived += chunk =>
            CompleteRange(chunk.TransferId, chunk.FileIndex, chunk.Offset, chunk.Data);
            newSession.InputReceived += (message, token) => OnSessionInputAsync(newSession, message, token);
            newSession.Closed += reason => OnSessionClosed(newSession, reason);
            lock (sync)
            {
                if (session is not null)
                {
                    client.Dispose();
                    newSession = null;
                    StatusChanged?.Invoke("已拒绝第二个并发客户端。");
                    return;
                }

                session = newSession;
            }

            await newSession.StartAsync(cancellationToken).ConfigureAwait(false);
            ConnectionChanged?.Invoke(true);
            StatusChanged?.Invoke("鸿蒙端已通过 PIN 配对并建立 TLS 会话。");
        }
        catch (Exception exception)
        {
            if (newSession is not null)
            {
                await newSession.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                tls?.Dispose();
                client.Dispose();
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                StatusChanged?.Invoke($"客户端连接失败：{exception.Message}");
            }
        }
    }

    private async Task AuthenticatePairingAsync(SslStream tls, IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        ProtocolMessage ready = await ProtocolCodec.ReadFrameAsync(tls, cancellationToken).ConfigureAwait(false);
        if (ready.Type != ProtocolMessageTypes.PairReady || ready.Session != PairingSession || ready.Sequence != 1)
        {
            throw new ProtocolException("invalid_pair_ready", "The client did not signal pairing readiness.");
        }

        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        await ProtocolCodec.WriteFrameAsync(tls,
            ProtocolCodec.Encode(ProtocolMessageTypes.PairChallenge, PairingSession, 1,
                new { nonce = Convert.ToBase64String(nonce) }), cancellationToken).ConfigureAwait(false);
        StatusChanged?.Invoke("已发送配对挑战，等待客户端身份验证。");

        ProtocolMessage response = await ProtocolCodec.ReadFrameAsync(tls, cancellationToken).ConfigureAwait(false);
        if (response.Session != PairingSession)
        {
            throw new ProtocolException("invalid_pair_response", "The client sent an invalid pairing response.");
        }

        // 正常 PIN 配对的应答序号是 2；重连失败回落后必须是 3。
        uint expectedPinSequence = 2;
        if (response.Type == ProtocolMessageTypes.PairResume && response.Sequence == 2)
        {
            string? proof = response.Payload.GetProperty("proof").GetString();
            if (PairingCredential.Verify(pairingCredential, nonce, proof))
            {
                StatusChanged?.Invoke("已验证已保存的重连凭据，无需再次输入 PIN。");
                await AcceptPairingAsync(tls, pairingCredential!, 2, cancellationToken).ConfigureAwait(false);
                return;
            }

            // 凭据失效不应把用户逼进"必须手工清理才能重新配对"的死胡同。
            // 在同一个连接内立刻下发第二次挑战，让客户端就地回落到 PIN。
            StatusChanged?.Invoke("重连凭据已失效，已回落到 PIN 配对。");
            nonce = RandomNumberGenerator.GetBytes(32);
            await ProtocolCodec.WriteFrameAsync(tls,
                ProtocolCodec.Encode(ProtocolMessageTypes.PairChallenge, PairingSession, 2,
                    new { nonce = Convert.ToBase64String(nonce), previousFailure = "credential_rejected" }),
                cancellationToken).ConfigureAwait(false);

            expectedPinSequence = 3;
            response = await ProtocolCodec.ReadFrameAsync(tls, cancellationToken).ConfigureAwait(false);
            if (response.Session != PairingSession)
            {
                throw new ProtocolException("invalid_pair_response", "The client sent an invalid pairing response.");
            }
        }

        if (response.Type != ProtocolMessageTypes.PinProof || response.Sequence != expectedPinSequence)
        {
            throw new ProtocolException("invalid_pair_response", "The client sent an unsupported pairing response.");
        }

        uint resultSequence = expectedPinSequence;
        StatusChanged?.Invoke("已收到 PIN 证明，正在校验。");
        string? pinProof = response.Payload.GetProperty("proof").GetString();
        int attempts = failedPinAttempts.GetOrAdd(remoteAddress, 0);
        bool expired = DateTimeOffset.UtcNow > pinExpiresAt;
        bool locked = attempts >= MaxPinAttempts;
        bool verified = !expired && !locked && PairingPin.Verify(pinCode, certificate.Certificate.RawData, nonce, pinProof);
        if (!verified)
        {
            failedPinAttempts.AddOrUpdate(remoteAddress, 1, (_, current) => current + 1);
            string reason = expired ? "pin_expired" : locked ? "pin_locked" : "pin_rejected";
            await RejectPairingAsync(tls, reason, resultSequence, cancellationToken).ConfigureAwait(false);
            throw new ProtocolException(reason, $"PIN pairing failed: {reason}.");
        }

        failedPinAttempts.TryRemove(remoteAddress, out _);
        pairingCredential = PairingCredential.Issue();
        try
        {
            pairingGrantStore.Save(Fingerprint, pairingCredential);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            StatusChanged?.Invoke($"重连凭据无法持久保存：{exception.Message}");
        }
        await AcceptPairingAsync(tls, pairingCredential, resultSequence, cancellationToken).ConfigureAwait(false);
    }

    private async Task AcceptPairingAsync(SslStream tls, string credential, uint sequence,
        CancellationToken cancellationToken)
    {
        await ProtocolCodec.WriteFrameAsync(tls,
            ProtocolCodec.Encode(ProtocolMessageTypes.PairResult, PairingSession, sequence,
                new
                {
                    accepted = true,
                    caCertificate = CertificatePem,
                    fingerprint = Fingerprint,
                    credential
                }), cancellationToken).ConfigureAwait(false);
    }

    private static async Task RejectPairingAsync(SslStream tls, string reason, uint sequence,
        CancellationToken cancellationToken)
    {
        await ProtocolCodec.WriteFrameAsync(tls,
            ProtocolCodec.Encode(ProtocolMessageTypes.PairResult, PairingSession, sequence,
                new { accepted = false, reason }), cancellationToken).ConfigureAwait(false);
    }

    private async Task OnSessionInputAsync(SecureSession session, ProtocolMessage message,
        CancellationToken cancellationToken)
    {
        uint eventId = message.Payload.GetProperty("eventId").GetUInt32();
        int result;
        try
        {
            result = RemoteInputReceived?.Invoke(message) ?? 400;
        }
        catch (Exception exception)
        {
            StatusChanged?.Invoke($"鸿蒙输入注入失败：{exception.Message}");
            result = 400;
        }
        string acknowledgementType = message.Type == ProtocolMessageTypes.Control
            ? ProtocolMessageTypes.ControlAck
            : ProtocolMessageTypes.InputAck;
        await session.SendMessageAsync(acknowledgementType, new { eventId, result }, cancellationToken)
            .ConfigureAwait(false);
    }

    private void OnSessionMessage(ProtocolMessage message)
    {
        if (message.Type == ProtocolMessageTypes.SyntheticAck)
        {
            uint probeId = message.Payload.GetProperty("probeId").GetUInt32();
            if (pendingProbes.TryRemove(probeId, out long startedAt))
            {
                double elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                SyntheticAcknowledged?.Invoke(probeId, elapsedMs);
            }
        }
        else if (message.Type is ProtocolMessageTypes.InputAck or ProtocolMessageTypes.ControlAck)
        {
            uint eventId = message.Payload.GetProperty("eventId").GetUInt32();
            int result = message.Payload.GetProperty("result").GetInt32();
            if (pendingInputAcks.TryRemove(eventId, out PendingInputAck? pending))
            {
                double elapsedMs = Stopwatch.GetElapsedTime(pending.StartedAt).TotalMilliseconds;
                InputAcknowledged?.Invoke(eventId, result, elapsedMs);
                pending.Completion?.TrySetResult(new InputAcknowledgement(eventId, result, elapsedMs));
            }
        }
        else if (message.Type == ProtocolMessageTypes.DisplayInfo)
        {
            var info = new RemoteDisplayInfo(
                message.Payload.GetProperty("width").GetInt32(),
                message.Payload.GetProperty("height").GetInt32(),
                message.Payload.GetProperty("densityDpi").GetInt32());
            DisplayInfoReceived?.Invoke(info);
        }
        else if (message.Type == ProtocolMessageTypes.Clipboard)
        {
            ClipboardReceived?.Invoke(ClipboardText.Decode(message.Payload));
        }
        else if (message.Type is ProtocolMessageTypes.FileOffer or ProtocolMessageTypes.FileChunk
            or ProtocolMessageTypes.FileDone or ProtocolMessageTypes.FileAbort
            or ProtocolMessageTypes.FileRequest)
        {
            HandleFileMessage(message);
        }
    }

    /// <summary>
    /// 文件帧在读泵线程上同步处理：分块必须按序落盘，异步化会让相邻块乱序。
    /// fileOffer 现在只是"通知"，不落盘、不传输；数据要等到 fileRequest。
    /// 任何校验失败都回一条 fileAbort 并清理，绝不留半截文件。
    /// </summary>
    private void HandleFileMessage(ProtocolMessage message)
    {
        uint transferId;
        try
        {
            transferId = message.Payload.GetProperty("transferId").GetUInt32();
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException
            or FormatException)
        {
            StatusChanged?.Invoke("收到无法解析的文件帧，已忽略。");
            return;
        }

        try
        {
            switch (message.Type)
            {
                case ProtocolMessageTypes.FileOffer:
                    var files = message.Payload.GetProperty("files").EnumerateArray()
                        .Select(element => new FileTransferFile(
                            element.GetProperty("name").GetString() ?? "file",
                            element.GetProperty("size").GetInt64()))
                        .ToArray();
                    // 只是声明：不建目录、不传数据，等读取流按需来要范围。
                    // 若该传输已经在接收中（响应取用请求时对端不再重发声明，这里只是兜底），
                    // 忽略即可，重建剪贴板会打断正在进行的粘贴。
                    if (pendingInbound.ContainsKey(transferId))
                    {
                        break;
                    }

                    pendingInbound[transferId] = files;
                    FilesAnnounced?.Invoke(new FileAnnouncement(transferId, files));
                    break;
                case ProtocolMessageTypes.FileRequest:
                    // 不带范围字段 = 对端整体取用（鸿蒙侧），保持原有整文件推送。
                    if (!message.Payload.TryGetProperty("fileIndex", out _))
                    {
                        ServeRequestedFiles(transferId);
                    }

                    break;
                case ProtocolMessageTypes.FileChunk:
                    CompleteRange(transferId,
                        message.Payload.GetProperty("fileIndex").GetInt32(),
                        message.Payload.GetProperty("offset").GetInt64(),
                        Convert.FromBase64String(
                            message.Payload.GetProperty("data").GetString() ?? string.Empty));
                    break;
                case ProtocolMessageTypes.FileDone:
                    pendingInbound.TryRemove(transferId, out _);
                    StatusChanged?.Invoke("文件已取回。");
                    break;
                case ProtocolMessageTypes.FileAbort:
                    string reason = message.Payload.TryGetProperty("reason", out var reasonElement)
                        ? reasonElement.GetString() ?? "aborted"
                        : "aborted";
                    pendingInbound.TryRemove(transferId, out _);
                    pendingOutbound.TryRemove(transferId, out _);
                    FailRanges(transferId, reason);
                    StatusChanged?.Invoke($"文件传输被中断：{reason}。");
                    break;
            }
        }
        catch (Exception exception)
        {
            string reason = exception is FileTransferException transferException
                ? transferException.Reason
                : exception.Message;
            FailRanges(transferId, reason);
            StatusChanged?.Invoke($"文件传输失败：{reason}。");
            _ = SendFileAbortAsync(transferId, reason);
        }
    }

    /// <summary>把收到的数据块交还给等待中的范围请求：只匹配完全相同的键。</summary>
    private void CompleteRange(uint transferId, int fileIndex, long offset, ReadOnlyMemory<byte> data)
    {
        TaskCompletionSource<ReadOnlyMemory<byte>>? completion;
        lock (rangeGate)
        {
            if (!pendingRanges.Remove((transferId, fileIndex, offset), out completion))
            {
                // 迟到的重复应答：请求方可能已超时重发过，忽略即可。
                return;
            }
        }

        completion.TrySetResult(data);
    }

    /// <summary>会话断开时让所有在途范围请求立刻失败，避免读取方永久阻塞。</summary>
    private void FailAllRanges(string reason)
    {
        List<TaskCompletionSource<ReadOnlyMemory<byte>>> matched;
        lock (rangeGate)
        {
            matched = [.. pendingRanges.Values];
            pendingRanges.Clear();
        }

        foreach (TaskCompletionSource<ReadOnlyMemory<byte>> item in matched)
        {
            item.TrySetException(new FileTransferException(reason));
        }
    }

    private void FailRanges(uint transferId, string reason)
    {
        List<TaskCompletionSource<ReadOnlyMemory<byte>>> matched = [];
        lock (rangeGate)
        {
            foreach ((uint TransferId, int FileIndex, long Offset) key in pendingRanges.Keys.ToArray())
            {
                if (key.TransferId == transferId)
                {
                    matched.Add(pendingRanges[key]);
                    pendingRanges.Remove(key);
                }
            }
        }

        foreach (TaskCompletionSource<ReadOnlyMemory<byte>> item in matched)
        {
            item.TrySetException(new FileTransferException(reason));
        }
    }

    /// <summary>对端请求取走某个已声明的传输：这时才真正开始流数据。</summary>
    private void ServeRequestedFiles(uint transferId)
    {
        if (!pendingOutbound.TryRemove(transferId, out IReadOnlyList<(string Path, string Name)>? entries))
        {
            return;
        }

        _ = ServeAsync(transferId, entries);
    }

    /// <summary>
    /// 把本地文件整份推给对端（鸿蒙侧取用）。走二进制分块：
    /// 之前这条路径用 base64 + JSON，对端每条都要 JSON 解析 + 解码，
    /// 3.8 GB 的文件会把接收线程堵住，连心跳都被挤出超时。
    /// </summary>
    private async Task ServeAsync(uint transferId, IReadOnlyList<(string Path, string Name)> entries)
    {
        if (GetConnectedSessionOrNull() is not { } current)
        {
            return;
        }

        try
        {
            StatusChanged?.Invoke($"正在发送 {entries.Count} 个文件…");
            const int pushChunkBytes = RemoteRangeStream.ChunkBytes;
            byte[] buffer = new byte[pushChunkBytes];
            long total = 0;
            foreach ((string path, string _) in entries)
            {
                total += new FileInfo(path).Length;
            }

            long sent = 0;
            long lastReported = -1;
            for (int fileIndex = 0; fileIndex < entries.Count; fileIndex++)
            {
                await using var stream = new FileStream(entries[fileIndex].Path, FileMode.Open, FileAccess.Read,
                    FileShare.Read, pushChunkBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                long offset = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    // 用户正在操作时先让一下：花几毫秒把 socket 里排队的批量数据消化掉，
                    // 键鼠帧就不用排在它们后面。手一停立刻恢复满速。
                    if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastInputAt))
                        < TimeSpan.FromMilliseconds(200))
                    {
                        await Task.Delay(5).ConfigureAwait(false);
                    }

                    await current.SendBinaryChunkAsync(transferId, fileIndex, offset,
                        buffer.AsMemory(0, read)).ConfigureAwait(false);
                    offset += read;
                    sent += read;
                    if (sent - lastReported >= 4 * 1024 * 1024)
                    {
                        lastReported = sent;
                        FileTransferProgress?.Invoke(transferId, sent, total);
                    }
                }
            }

            await current.SendMessageAsync(ProtocolMessageTypes.FileDone, new { transferId })
                .ConfigureAwait(false);
            FileTransferProgress?.Invoke(transferId, sent, total);
            StatusChanged?.Invoke($"已发送 {entries.Count} 个文件。");
        }
        catch (Exception exception)
        {
            StatusChanged?.Invoke($"文件发送失败：{exception.Message}。");
            await SendFileAbortAsync(transferId, exception.Message).ConfigureAwait(false);
        }
    }

    private async Task SendFileAbortAsync(uint transferId, string reason)
    {        if (GetConnectedSessionOrNull() is not { } current)
        {
            return;
        }

        try
        {
            await current.SendMessageAsync(ProtocolMessageTypes.FileAbort, new { transferId, reason })
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 对端已断开时无需再通知。
        }
    }

    private void FailPendingInputAcknowledgements(string reason)
    {
        foreach (uint eventId in pendingInputAcks.Keys)
        {
            if (pendingInputAcks.TryRemove(eventId, out PendingInputAck? pending))
            {
                pending.Completion?.TrySetException(new IOException(reason));
            }
        }
    }

    private void OnSessionClosed(SecureSession? closedSession, string reason)
    {
        if (closedSession is null)
        {
            return;
        }

        lock (sync)
        {
            if (!ReferenceEquals(session, closedSession))
            {
                _ = Task.Run(() => closedSession.DisposeAsync());
                return;
            }
            session = null;
        }

        pendingProbes.Clear();
        FailPendingInputAcknowledgements(reason);
        pendingOutbound.Clear();
        pendingInbound.Clear();
        FailAllRanges("session_closed");
        ConnectionChanged?.Invoke(false);
        StatusChanged?.Invoke($"会话已断开：{reason}");
        _ = Task.Run(() => closedSession.DisposeAsync());
    }

    private SecureSession GetConnectedSession()
    {
        return GetConnectedSessionOrNull() ?? throw new InvalidOperationException("No HarmonyOS client is connected.");
    }

    private SecureSession? GetConnectedSessionOrNull()
    {
        lock (sync)
        {
            return session?.IsConnected == true ? session : null;
        }
    }

    public async Task StopAsync()
    {
        Task? pendingAccept;
        SecureSession? current;
        CancellationTokenSource? currentLifetime;
        lock (sync)
        {
            if (stopped == 1)
            {
                return;
            }

            Interlocked.Exchange(ref stopped, 1);
            listener?.Stop();
            currentLifetime = lifetime;
            currentLifetime?.Cancel();
            pendingAccept = acceptTask;
            current = session;
            session = null;
            listener = null;
            acceptTask = null;
            lifetime = null;
        }

        FailPendingInputAcknowledgements("TLS 服务已停止。");
        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }

        if (pendingAccept is not null)
        {
            try
            {
                await pendingAccept.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await discoveryService.StopAsync().ConfigureAwait(false);
        currentLifetime?.Dispose();
        pendingProbes.Clear();
        pendingInputAcks.Clear();
        ConnectionChanged?.Invoke(false);
        StatusChanged?.Invoke("TLS 服务已停止。");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        FailAllRanges("disposed");
        certificate.Dispose();
        GC.SuppressFinalize(this);
    }
}
