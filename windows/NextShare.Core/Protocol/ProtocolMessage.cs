using System.Text.Json;
using System.Text.Json.Serialization;

namespace NextShare.Core.Protocol;

public static class ProtocolMessageTypes
{
    public const string Hello = "hello";
    public const string HelloAck = "helloAck";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Synthetic = "synthetic";
    public const string SyntheticAck = "syntheticAck";
    public const string Error = "error";
    public const string PairReady = "pairReady";
    public const string PairChallenge = "pairChallenge";
    public const string PinProof = "pinProof";
    public const string PairResume = "pairResume";
    public const string PairResult = "pairResult";
    public const string Key = "key";
    public const string MouseMove = "mouseMove";
    public const string MouseNormalized = "mouseNormalized";
    public const string MouseButton = "mouseButton";
    public const string MouseWheel = "mouseWheel";
    public const string InputAck = "inputAck";
    public const string Control = "control";
    public const string ControlAck = "controlAck";
    public const string DisplayInfo = "displayInfo";
    public const string Clipboard = "clipboard";
    public const string FileOffer = "fileOffer";
    public const string FileChunk = "fileChunk";
    public const string FileDone = "fileDone";
    public const string FileAbort = "fileAbort";
    /// <summary>对端索取某个已声明的传输，收到后才开始流数据。</summary>
    public const string FileRequest = "fileRequest";
}

public sealed class ProtocolMessage
{
    [JsonPropertyName("v")]
    public int Version { get; init; } = ProtocolCodec.CurrentVersion;

    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    [JsonPropertyName("session")]
    public string Session { get; init; } = string.Empty;

    [JsonPropertyName("seq")]
    public uint Sequence { get; init; }

    [JsonPropertyName("payload")]
    public JsonElement Payload { get; init; }
}

public static class ProtocolCodec
{
    /// <summary>二进制分块帧的首字节标记；JSON 载荷必以 '{' 开头，不会冲突。</summary>
    public const byte BinaryFrameMarker = 0x00;

    /// <summary>输入事件帧的标记：和文件块共用二进制外框，靠首字节区分。</summary>
    public const byte InputFrameMarker = 0x01;

    public const byte InputHeaderBytes = 7;

    public static class InputKind
    {
        public const byte Key = 1;
        public const byte MouseMove = 2;
        public const byte MouseButton = 3;
        public const byte MouseWheel = 4;
    }

    /// <summary>二进制分块头长度：标记 + 传输号(4) + 文件序号(4) + 偏移(8)。</summary>
    public const int BinaryHeaderBytes = 17;

    public const int CurrentVersion = 2;
    /// <summary>帧上限：文件块走二进制后不再受 base64 膨胀约束，256 KiB 让每块的固定开销摊薄 4 倍。</summary>
    public const int MaxPayloadBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false
    };

    public static byte[] Encode<T>(string type, string session, uint sequence, T payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var message = new ProtocolMessage
        {
            Type = type,
            Session = session,
            Sequence = sequence,
            Payload = JsonSerializer.SerializeToElement(payload, JsonOptions)
        };
        return JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
    }

    public static ProtocolMessage Decode(ReadOnlyMemory<byte> payload)
    {
        ProtocolMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<ProtocolMessage>(payload.Span, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new ProtocolException("invalid_json", "The frame contains invalid JSON.", exception);
        }

        if (message is null)
        {
            throw new ProtocolException("invalid_message", "The frame does not contain a message.");
        }

        if (message.Version != CurrentVersion)
        {
            throw new ProtocolException("unsupported_version", $"Unsupported protocol version {message.Version}.");
        }

        if (string.IsNullOrWhiteSpace(message.Type) || message.Type.Length > 32)
        {
            throw new ProtocolException("invalid_type", "The message type is missing or too long.");
        }

        if (string.IsNullOrWhiteSpace(message.Session) || message.Session.Length > 64)
        {
            throw new ProtocolException("invalid_session", "The session identifier is missing or too long.");
        }

        if (message.Sequence == 0)
        {
            throw new ProtocolException("invalid_sequence", "Message sequence numbers start at one.");
        }

        if (message.Payload.ValueKind != JsonValueKind.Object)
        {
            throw new ProtocolException("invalid_payload", "The message payload must be a JSON object.");
        }

        return message;
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload.Length == 0 || payload.Length > MaxPayloadBytes)
        {
            throw new ProtocolException("invalid_frame_size", $"Frame payload size {payload.Length} is invalid.");
        }

        byte[] header = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ProtocolMessage> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] payload = await ReadPayloadAsync(stream, cancellationToken).ConfigureAwait(false);
        return Decode(payload);
    }

    /// <summary>读取一个完整帧的原始载荷；调用方自行判断是 JSON 还是二进制分块。</summary>
    public static async Task<byte[]> ReadPayloadAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int payloadSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
        if (payloadSize <= 0 || payloadSize > MaxPayloadBytes)
        {
            throw new ProtocolException("invalid_frame_size", $"Frame payload size {payloadSize} is invalid.");
        }

        byte[] payload = new byte[payloadSize];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    /// <summary>
    /// 编码文件数据块。二进制帧不套 JSON、不做 base64：
    /// 省掉 33% 的体积膨胀与编解码开销，帧长上限也因此能放更大的块。
    /// 首字节用 0x00 作标记——JSON 对象必定以 '{' 开头，两者不会混淆。
    /// </summary>
    public static byte[] EncodeBinaryChunk(uint transferId, int fileIndex, long offset,
        ReadOnlySpan<byte> data)
    {
        byte[] frame = new byte[BinaryHeaderBytes + data.Length];
        frame[0] = BinaryFrameMarker;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), transferId);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), fileIndex);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(9), offset);
        data.CopyTo(frame.AsSpan(BinaryHeaderBytes));
        return frame;
    }

    /// <summary>[标记][类型][eventId(4)][silent(1)][载荷]</summary>
    private static byte[] EncodeInputFrame(byte kind, uint eventId, bool silent, ReadOnlySpan<byte> body)
    {
        byte[] frame = new byte[InputHeaderBytes + body.Length];
        frame[0] = InputFrameMarker;
        frame[1] = kind;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), eventId);
        frame[6] = silent ? (byte)1 : (byte)0;
        body.CopyTo(frame.AsSpan(InputHeaderBytes));
        return frame;
    }

    public static byte[] EncodeKeyInput(uint eventId, bool silent, int keyCode, byte action)
    {
        byte[] body = new byte[3];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)keyCode);
        body[2] = action;
        return EncodeInputFrame(InputKind.Key, eventId, silent, body);
    }

    public static byte[] EncodeMouseMoveInput(uint eventId, bool silent, int deltaX, int deltaY)
    {
        byte[] body = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(body, deltaX);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(4), deltaY);
        return EncodeInputFrame(InputKind.MouseMove, eventId, silent, body);
    }

    public static byte[] EncodeMouseButtonInput(uint eventId, bool silent, int button, byte action)
    {
        byte[] body = [(byte)button, action];
        return EncodeInputFrame(InputKind.MouseButton, eventId, silent, body);
    }

    public static byte[] EncodeMouseWheelInput(uint eventId, bool silent, int deltaX, int deltaY)
    {
        byte[] body = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(body, deltaX);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(4), deltaY);
        return EncodeInputFrame(InputKind.MouseWheel, eventId, silent, body);
    }

    public static bool TryDecodeBinaryChunk(ReadOnlySpan<byte> payload, out BinaryChunk? chunk)
    {
        chunk = null;
        if (payload.Length < BinaryHeaderBytes || payload[0] != BinaryFrameMarker)
        {
            return false;
        }

        uint transferId = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(payload[1..]);
        int fileIndex = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(payload[5..]);
        long offset = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(payload[9..]);
        // 直接引用原载荷切片，不再复制一份数据。
        chunk = new BinaryChunk(transferId, fileIndex, offset,
            payload[BinaryHeaderBytes..].ToArray());
        return true;
    }
}

/// <summary>直接以二进制传输的文件数据块：1 字节标记 + 传输号 + 文件序号 + 偏移 + 原始数据。</summary>
public sealed record BinaryChunk(uint TransferId, int FileIndex, long Offset, ReadOnlyMemory<byte> Data);
