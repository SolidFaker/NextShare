using System.Diagnostics;
using NextShare.Core.Protocol;

namespace NextShare.Core.Networking;

public sealed class SecureSession : IAsyncDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);
    // 大文件传输期间对端可能在忙，把容忍度放宽；配合收发双向判活，避免误杀。
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(12);

    private readonly Stream stream;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly CancellationTokenSource lifetime;
    private Task receiveTask = Task.CompletedTask;
    private Task heartbeatTask = Task.CompletedTask;
    private uint sendSequence;
    private uint receiveSequence;
    private long lastReceivedAt;
    private long lastSentAt;
    private int closed;
    private int closeSignaled;
    private int disposed;

    public SecureSession(Stream stream, CancellationToken cancellationToken)
    {
        this.stream = stream;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SessionId = Guid.NewGuid().ToString("N");
        lastReceivedAt = Stopwatch.GetTimestamp();
    }

    public string SessionId { get; }
    public bool IsConnected => closed == 0;

    public event Action<ProtocolMessage>? MessageReceived;
    public event Func<ProtocolMessage, CancellationToken, Task>? InputReceived;
    public event Action<string>? Closed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await SendMessageAsync(ProtocolMessageTypes.Hello,
            new { device = "windows", protocol = ProtocolCodec.CurrentVersion }, cancellationToken)
            .ConfigureAwait(false);
        receiveTask = Task.Run(() => ReceiveLoopAsync(lifetime.Token));
        heartbeatTask = Task.Run(() => HeartbeatLoopAsync(lifetime.Token));
    }

    public async Task SendMessageAsync<T>(string type, T payload, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("The secure session is closed.");
        }

        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            uint sequence = ++sendSequence;
            byte[] encoded = ProtocolCodec.Encode(type, SessionId, sequence, payload);
            await ProtocolCodec.WriteFrameAsync(stream, encoded, cancellationToken).ConfigureAwait(false);
            lastSentAt = Stopwatch.GetTimestamp();
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>收到二进制文件数据块时触发；不参与 JSON 序号校验，按 (传输号, 文件序号, 偏移) 匹配。</summary>
    public event Action<BinaryChunk>? BinaryChunkReceived;

    /// <summary>发送文件数据块：走原始二进制帧，不占 JSON 序号，也不做 base64。</summary>
    public async Task SendBinaryChunkAsync(uint transferId, int fileIndex, long offset,
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("The secure session is closed.");
        }

        byte[] frame = ProtocolCodec.EncodeBinaryChunk(transferId, fileIndex, offset, data.Span);
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ProtocolCodec.WriteFrameAsync(stream, frame, cancellationToken).ConfigureAwait(false);
            lastSentAt = Stopwatch.GetTimestamp();
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>发送原始二进制帧（输入事件用）：不占 JSON 序号。</summary>
    public async Task SendRawBinaryAsync(byte[] frame, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("The secure session is closed.");
        }

        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ProtocolCodec.WriteFrameAsync(stream, frame, cancellationToken).ConfigureAwait(false);
            lastSentAt = Stopwatch.GetTimestamp();
        }
        finally
        {
            writeLock.Release();
        }
    }

    public Task SendSyntheticAsync(uint probeId, CancellationToken cancellationToken = default)
    {
        return SendMessageAsync(ProtocolMessageTypes.Synthetic,
            new { probeId, eventType = "mouseMove", dx = 0, dy = 0 }, cancellationToken);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[] payload = await ProtocolCodec.ReadPayloadAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
                lastReceivedAt = Stopwatch.GetTimestamp();

                // 二进制分块不套 JSON：直接交给按需读取流，不参与序号/会话校验。
                if (ProtocolCodec.TryDecodeBinaryChunk(payload, out BinaryChunk? chunk))
                {
                    BinaryChunkReceived?.Invoke(chunk!);
                    continue;
                }

                ProtocolMessage message = ProtocolCodec.Decode(payload);
                ValidateMessage(message);

                switch (message.Type)
                {
                    case ProtocolMessageTypes.HelloAck:
                        MessageReceived?.Invoke(message);
                        break;
                    case ProtocolMessageTypes.Ping:
                        long sentAt = message.Payload.GetProperty("sentAt").GetInt64();
                        await SendMessageAsync(ProtocolMessageTypes.Pong, new { sentAt }, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case ProtocolMessageTypes.Pong:
                        break;
                    case ProtocolMessageTypes.Synthetic:
                        uint probeId = message.Payload.GetProperty("probeId").GetUInt32();
                        MessageReceived?.Invoke(message);
                        await SendMessageAsync(ProtocolMessageTypes.SyntheticAck, new { probeId }, cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case ProtocolMessageTypes.SyntheticAck:
                    case ProtocolMessageTypes.InputAck:
                    case ProtocolMessageTypes.ControlAck:
                    case ProtocolMessageTypes.DisplayInfo:
                    case ProtocolMessageTypes.Clipboard:
                    case ProtocolMessageTypes.FileOffer:
                    case ProtocolMessageTypes.FileChunk:
                    case ProtocolMessageTypes.FileDone:
                    case ProtocolMessageTypes.FileAbort:
                    case ProtocolMessageTypes.FileRequest:
                        MessageReceived?.Invoke(message);
                        break;
                    case ProtocolMessageTypes.Key:
                    case ProtocolMessageTypes.MouseMove:
                    case ProtocolMessageTypes.MouseNormalized:
                    case ProtocolMessageTypes.MouseButton:
                    case ProtocolMessageTypes.MouseWheel:
                    case ProtocolMessageTypes.Control:
                        if (InputReceived is null)
                        {
                            throw new ProtocolException("unexpected_type", $"Unexpected message type {message.Type}.");
                        }
                        await InputReceived.Invoke(message, cancellationToken).ConfigureAwait(false);
                        break;
                    case ProtocolMessageTypes.Error:
                        throw new ProtocolException("remote_error",
                            message.Payload.GetProperty("message").GetString() ?? "The peer reported an error.");
                    default:
                        throw new ProtocolException("unexpected_type", $"Unexpected message type {message.Type}.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SignalClosed(exception is ProtocolException protocolException
                ? $"{protocolException.Code}: {protocolException.Message}"
                : exception.Message);
        }
        finally
        {
            CloseCore();
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                // 双向判活：正在持续发送大量数据时，对端可能来不及回 pong，
                // 但只要写出还在推进就说明链路是活的，不该被判死。
                bool inboundFresh = Stopwatch.GetElapsedTime(lastReceivedAt) <= HeartbeatTimeout;
                bool outboundFresh = Stopwatch.GetElapsedTime(lastSentAt) <= HeartbeatTimeout;
                if (!inboundFresh && !outboundFresh)
                {
                    throw new TimeoutException("The secure session heartbeat timed out.");
                }

                await SendMessageAsync(ProtocolMessageTypes.Ping,
                    new { sentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            SignalClosed(exception is ProtocolException protocolException
                ? $"{protocolException.Code}: {protocolException.Message}"
                : exception.Message);
        }
        finally
        {
            CloseCore();
        }
    }

    private void ValidateMessage(ProtocolMessage message)
    {
        if (!string.Equals(message.Session, SessionId, StringComparison.Ordinal))
        {
            throw new ProtocolException("invalid_session", "The peer used a different session identifier.");
        }

        uint expectedSequence = receiveSequence + 1;
        if (message.Sequence != expectedSequence)
        {
            throw new ProtocolException("invalid_sequence",
                $"Expected sequence {expectedSequence} but received {message.Sequence}.");
        }

        if (receiveSequence == 0 && message.Type != ProtocolMessageTypes.HelloAck)
        {
            throw new ProtocolException("expected_hello_ack", "The first peer message must be helloAck.");
        }

        if (receiveSequence > 0 && message.Type == ProtocolMessageTypes.HelloAck)
        {
            throw new ProtocolException("unexpected_hello_ack", "The peer repeated helloAck.");
        }

        receiveSequence = message.Sequence;
    }

    private void SignalClosed(string reason)
    {
        if (Interlocked.Exchange(ref closeSignaled, 1) == 0)
        {
            Closed?.Invoke(reason);
        }
    }

    private void CloseCore()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
        {
            return;
        }

        lifetime.Cancel();
        stream.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        CloseCore();
        try
        {
            await Task.WhenAll(receiveTask, heartbeatTask).ConfigureAwait(false);
        }
        catch
        {
        }

        writeLock.Dispose();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
