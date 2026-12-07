using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NextShare.HuaweiShare;

/// <summary>
/// DFile 传输层：8 字节帧头、参数设置帧、文件清单帧、数据块，以及它们各自的加密封装。
///
/// 它和 24 字节的会话帧是两套完全不同的东西：DFile 走手机另外连过来的一条数据连接，
/// 帧头只有 8 字节，而且是**大端**，长度字段只有 16 位。两套帧头一旦混用，
/// 长度会被静默解释成天文数字，所以这一层独立成形，每个偏移都按对端实际发出的字节取。
///
/// 三处加密的形态并不一致，这也是容易写错的地方：
/// 控制帧把 12 字节 nonce 放在**末尾**，数据块也放末尾，而会话帧（module 21）放在**开头**；
/// 控制帧的明文自己带一份帧头，用来发现外层帧头被篡改。
/// </summary>
public static class HuaweiDfileFrame
{
    /// <summary>帧头字节数。</summary>
    public const int HeaderBytes = 8;

    /// <summary>单个 DFile 帧的载荷上限（含加密开销）。</summary>
    public const int MaxPayloadBytes = 14720;

    /// <summary>双方协商的默认帧长；一个数据块的有效内容因此是 1422 字节。</summary>
    public const int DefaultFrameBytes = 1472;

    /// <summary>数据块里有效内容的字节数：帧长减去两层头和加密开销。</summary>
    public const int MaxDataBytes = DefaultFrameBytes - HeaderBytes - 6 - 8 - 16 - 12;

    /// <summary>
    /// 加密控制帧的最小载荷：8 字节时间戳 + 8 字节内层帧头 + 16 字节标签 + 12 字节 nonce。
    /// </summary>
    public const int ControlOverheadBytes = 44;

    /// <summary>
    /// 单个文件的理论上限。序号是 uint32，每块最多 1422 字节，再大的文件在协议里无法表达，
    /// 与其在传到一半时溢出不如提前拒绝。
    /// </summary>
    public const long MaxFileBytes = MaxDataBytes * (long)uint.MaxValue;

    public const byte KindFileHeader = 1;
    public const byte KindHeaderAck = 2;
    public const byte KindData = 4;
    public const byte KindFlowControl = 5;
    public const byte KindDone = 6;
    public const byte KindDoneAck = 7;
    public const byte KindSettings = 8;
    public const byte KindReset = 9;
    public const byte KindKeepAlive = 11;

    /// <summary>数据块边界标记：0 首块未结束，1 中间块，3 末块。</summary>
    public const byte DataFlagFirst = 0;
    public const byte DataFlagMiddle = 1;
    public const byte DataFlagLast = 3;

    /// <summary>日志与异常里用的中文帧类型名。</summary>
    public static string DescribeKind(byte kind) => kind switch
    {
        KindFileHeader => "文件清单",
        KindHeaderAck => "清单确认",
        KindData => "数据块",
        KindFlowControl => "流控",
        KindDone => "传输完成",
        KindDoneAck => "完成确认",
        KindSettings => "参数设置",
        KindReset => "重置",
        KindKeepAlive => "保活",
        _ => $"未知类型 {kind}"
    };

    /// <summary>把一段载荷包成一帧；只做长度校验，不加密。</summary>
    public static byte[] Pack(byte kind, byte flags, ushort session, ushort transaction, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "DFile 帧载荷超过上限。");
        }

        byte[] frame = new byte[HeaderBytes + payload.Length];
        new HuaweiDfileHeader(kind, flags, session, transaction, (ushort)payload.Length).Write(frame);
        payload.CopyTo(frame.AsSpan(HeaderBytes));
        return frame;
    }
}

/// <summary>DFile 的 8 字节帧头；与 24 字节会话帧头无关。</summary>
public readonly record struct HuaweiDfileHeader(byte Kind, byte Flags, ushort Session, ushort Transaction, ushort Size)
{
    public static HuaweiDfileHeader Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < HuaweiDfileFrame.HeaderBytes)
        {
            throw new InvalidDataException("DFile 帧头不完整。");
        }

        return new HuaweiDfileHeader(
            data[0],
            data[1],
            BinaryPrimitives.ReadUInt16BigEndian(data[2..]),
            BinaryPrimitives.ReadUInt16BigEndian(data[4..]),
            BinaryPrimitives.ReadUInt16BigEndian(data[6..]));
    }

    public void Write(Span<byte> data)
    {
        if (data.Length < HuaweiDfileFrame.HeaderBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(data));
        }

        data[0] = Kind;
        data[1] = Flags;
        BinaryPrimitives.WriteUInt16BigEndian(data[2..], Session);
        BinaryPrimitives.WriteUInt16BigEndian(data[4..], Transaction);
        BinaryPrimitives.WriteUInt16BigEndian(data[6..], Size);
    }

    public bool IsKnownKind => Kind is >= HuaweiDfileFrame.KindFileHeader and <= 14;
}

/// <summary>
/// 手机的 DFile 参数设置帧。
///
/// 字段按大端排列：帧长、连接类型、版本、两个能力字、数据帧长、校验位，
/// 之后是一段保留区，保留区第 91 字节才是「清单/头部是否加密」的开关。
/// 这个偏移没有规律可循，只能按对端实测的布局取。
/// </summary>
public sealed record HuaweiDfileSettings(
    int Mtu,
    int ConnectionType,
    int Version,
    int DataFrameBytes,
    int CheckFlags,
    int HeaderEncryption,
    int CipherCapability)
{
    /// <summary>能被我们解析的最小长度。</summary>
    public const int MinimumBytes = 100;

    /// <summary>连接类型 2 是 WLAN；其余（P2P 等）没有实测过，不做猜测。</summary>
    public const int WirelessConnection = 2;

    /// <summary>校验位里的「头部加密」标志。</summary>
    public const int HeaderEncryptionFlag = 0x100;

    /// <summary>加密能力里的 AES-GCM 位。</summary>
    public const int AesGcmCapability = 1;

    public bool IsWireless => ConnectionType == WirelessConnection;

    /// <summary>对端声明支持加密头部，并且确实会加密。</summary>
    public bool SupportsEncryptedHeaders =>
        (CheckFlags & HeaderEncryptionFlag) != 0 && HeaderEncryption == 1;

    public bool SupportsAesGcm => (CipherCapability & AesGcmCapability) != 0;

    public static HuaweiDfileSettings Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < MinimumBytes)
        {
            throw new InvalidDataException(
                $"DFile 参数帧只有 {payload.Length} 字节，至少应有 {MinimumBytes} 字节。");
        }

        return new HuaweiDfileSettings(
            BinaryPrimitives.ReadUInt16BigEndian(payload),
            BinaryPrimitives.ReadUInt16BigEndian(payload[2..]),
            BinaryPrimitives.ReadInt32BigEndian(payload[4..]),
            BinaryPrimitives.ReadInt32BigEndian(payload[16..]),
            BinaryPrimitives.ReadInt32BigEndian(payload[20..]),
            payload[91],
            BinaryPrimitives.ReadInt32BigEndian(payload[96..]));
    }

    /// <summary>
    /// 我方的应答：声明 WLAN、帧长 1472、加密头部、AES-GCM。
    /// 手机读到这份应答才会开始发加密的清单和数据。
    /// </summary>
    public static byte[] EncodeReply(int frameBytes = HuaweiDfileFrame.DefaultFrameBytes)
    {
        byte[] payload = new byte[MinimumBytes];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)frameBytes);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), WirelessConnection);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(16), frameBytes);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(20), HeaderEncryptionFlag);
        payload[91] = 1;
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(96), AesGcmCapability);
        return payload;
    }
}

/// <summary>文件清单里的一项。</summary>
public readonly record struct HuaweiDfileFileEntry(ushort Id, long Size, string Name);

/// <summary>数据块解析结果：内容在调用方缓冲区里的位置。</summary>
public readonly record struct HuaweiDataChunk(ushort FileId, uint Sequence, int Offset, int Length);

/// <summary>
/// DFile 的加解密。
///
/// 密钥只取前 16 字节做 AES-128-GCM，附加数据固定是 64 个 ASCII 'A'，
/// 这两点与 DFile 的其它参数（帧长、连接类型）无关，是写死的常量。
/// </summary>
public static class HuaweiDfileCipher
{
    public const int NonceBytes = 12;
    public const int TagBytes = 16;

    private static readonly byte[] AssociatedData = Encoding.ASCII.GetBytes(new string('A', 64));

    private static ReadOnlySpan<byte> Aes128(ReadOnlySpan<byte> key)
    {
        if (key.Length < 16)
        {
            throw new ArgumentException("DFile 密钥至少要有 16 字节。", nameof(key));
        }

        return key[..16];
    }

    /// <summary>
    /// 加密一条控制帧（清单、确认、完成）。
    /// 明文是「8 字节时间戳 + 内层帧头 + 内层载荷」，内层帧头会在解密时与外层逐字段比对。
    /// </summary>
    public static byte[] SealControl(ReadOnlySpan<byte> key, HuaweiDfileHeader header, ReadOnlySpan<byte> payload)
    {
        byte[] plain = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt64BigEndian(plain, (ulong)(Environment.TickCount64 * 1000));
        // 内层帧头必须自带真实载荷长度：对端解密后会拿它和明文长度对账，
        // 沿用调用方传进来的 Size 会让每一条控制帧都被判成被篡改。
        (header with { Size = (ushort)payload.Length }).Write(plain.AsSpan(8));
        payload.CopyTo(plain.AsSpan(16));

        byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        byte[] ciphertext = new byte[plain.Length + TagBytes];
        using (AesGcm aes = new(Aes128(key), TagBytes))
        {
            aes.Encrypt(nonce, plain, ciphertext.AsSpan(0, plain.Length),
                ciphertext.AsSpan(plain.Length, TagBytes), AssociatedData);
        }

        byte[] inner = new byte[NonceBytes + ciphertext.Length];
        ciphertext.CopyTo(inner, 0);
        nonce.CopyTo(inner, ciphertext.Length);

        int size = inner.Length;
        byte[] frame = new byte[HuaweiDfileFrame.HeaderBytes + size];
        (header with { Size = (ushort)size }).Write(frame);
        inner.CopyTo(frame, HuaweiDfileFrame.HeaderBytes);
        return frame;
    }

    /// <summary>解密一条控制帧并返回内层载荷；内层帧头必须与外层完全一致。</summary>
    public static byte[] OpenControl(ReadOnlySpan<byte> key, HuaweiDfileHeader header, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HuaweiDfileFrame.ControlOverheadBytes)
        {
            throw new InvalidDataException(
                $"加密的 DFile 控制帧只有 {payload.Length} 字节，至少应有 {HuaweiDfileFrame.ControlOverheadBytes} 字节。");
        }

        ReadOnlySpan<byte> nonce = payload[^NonceBytes..];
        ReadOnlySpan<byte> sealedData = payload[..^NonceBytes];
        int plainLength = sealedData.Length - TagBytes;
        byte[] plain = new byte[plainLength];
        using (AesGcm aes = new(Aes128(key), TagBytes))
        {
            aes.Decrypt(nonce, sealedData[..^TagBytes], sealedData[^TagBytes..], plain, AssociatedData);
        }

        HuaweiDfileHeader inner = HuaweiDfileHeader.Read(plain.AsSpan(8));
        if (inner.Kind != header.Kind || inner.Flags != header.Flags ||
            inner.Session != header.Session || inner.Transaction != header.Transaction)
        {
            throw new InvalidDataException("DFile 控制帧的内层头部与外层不一致。");
        }

        if (inner.Size != plainLength - 16)
        {
            throw new InvalidDataException("DFile 控制帧的内层长度与声明不符。");
        }

        return plain[16..];
    }

    /// <summary>
    /// 解密一个数据块。
    /// 帧头之外的前 6 字节（文件号 + 序号）只是路由提示，真正的绑定在密文里：
    /// 明文开头若是 8 字节内层头，就必须与本帧的文件号、序号、事务号一致。
    /// </summary>
    public static HuaweiDataChunk OpenData(
        ReadOnlySpan<byte> key,
        HuaweiDfileHeader header,
        ReadOnlySpan<byte> payload,
        bool encryptedHeaders,
        Span<byte> plaintext)
    {
        if (payload.Length < HuaweiDfileFrame.ControlOverheadBytes - 2)
        {
            throw new InvalidDataException("DFile 数据帧太短。");
        }

        ushort fileId = BinaryPrimitives.ReadUInt16BigEndian(payload);
        uint sequence = BinaryPrimitives.ReadUInt32BigEndian(payload[2..]);
        ReadOnlySpan<byte> nonce = payload[^NonceBytes..];
        ReadOnlySpan<byte> sealedData = payload[6..^NonceBytes];
        int plainLength = sealedData.Length - TagBytes;
        if (plainLength <= 0 || plainLength > plaintext.Length)
        {
            throw new InvalidDataException("DFile 数据帧的明文长度不合理。");
        }

        using (AesGcm aes = new(Aes128(key), TagBytes))
        {
            aes.Decrypt(nonce, sealedData[..^TagBytes], sealedData[^TagBytes..],
                plaintext[..plainLength], AssociatedData);
        }

        int offset = 0;
        if (encryptedHeaders)
        {
            if (plainLength < 8)
            {
                throw new InvalidDataException("DFile 数据帧缺少加密的明文头部。");
            }

            ushort innerFile = BinaryPrimitives.ReadUInt16BigEndian(plaintext);
            uint innerSequence = BinaryPrimitives.ReadUInt32BigEndian(plaintext[2..]);
            ushort innerTransaction = BinaryPrimitives.ReadUInt16BigEndian(plaintext[6..]);
            if (innerFile != fileId || innerSequence != sequence || innerTransaction != header.Transaction)
            {
                throw new InvalidDataException("DFile 数据帧的明文头部与帧头不一致。");
            }

            offset = 8;
        }

        return new HuaweiDataChunk(fileId, sequence, offset, plainLength - offset);
    }

    /// <summary>加密一个数据块（与手机侧同一布局，供自测与回放使用）。</summary>
    public static byte[] SealData(
        ReadOnlySpan<byte> key,
        byte flags,
        ushort transaction,
        ushort fileId,
        uint sequence,
        ReadOnlySpan<byte> content,
        bool encryptedHeaders)
    {
        int inner = encryptedHeaders ? 8 : 0;
        byte[] plain = new byte[inner + content.Length];
        if (encryptedHeaders)
        {
            BinaryPrimitives.WriteUInt16BigEndian(plain, fileId);
            BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(2), sequence);
            BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(6), transaction);
        }

        content.CopyTo(plain.AsSpan(inner));

        byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        byte[] ciphertext = new byte[plain.Length + TagBytes];
        using (AesGcm aes = new(Aes128(key), TagBytes))
        {
            aes.Encrypt(nonce, plain, ciphertext.AsSpan(0, plain.Length),
                ciphertext.AsSpan(plain.Length, TagBytes), AssociatedData);
        }

        byte[] payload = new byte[6 + ciphertext.Length + NonceBytes];
        BinaryPrimitives.WriteUInt16BigEndian(payload, fileId);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(2), sequence);
        ciphertext.CopyTo(payload, 6);
        nonce.CopyTo(payload, 6 + ciphertext.Length);
        return HuaweiDfileFrame.Pack(HuaweiDfileFrame.KindData, flags, 0, transaction, payload);
    }
}

/// <summary>文件清单帧的编解码。</summary>
public static class HuaweiDfileFileList
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// 解析一帧文件清单。清单可以分多帧发送，每帧都以「总数」开头，
    /// 因此这里只校验总数，逐项交给调用方累积。
    /// </summary>
    public static List<HuaweiDfileFileEntry> Parse(ReadOnlySpan<byte> payload, int expectedCount)
    {
        if (payload.Length < 14)
        {
            throw new InvalidDataException("DFile 文件清单帧太短。");
        }

        int count = BinaryPrimitives.ReadUInt16BigEndian(payload);
        if (count != expectedCount)
        {
            throw new InvalidDataException($"手机宣告 {count} 个文件，与接收清单里的 {expectedCount} 个不一致。");
        }

        var entries = new List<HuaweiDfileFileEntry>();
        var seen = new HashSet<ushort>();
        int offset = 2;
        while (offset < payload.Length)
        {
            if (payload.Length - offset < 12)
            {
                throw new InvalidDataException("DFile 文件清单项被截断。");
            }

            ushort id = BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]);
            ulong size = BinaryPrimitives.ReadUInt64BigEndian(payload[(offset + 2)..]);
            int nameLength = BinaryPrimitives.ReadUInt16BigEndian(payload[(offset + 10)..]);
            offset += 12;

            if (nameLength == 0 || nameLength > payload.Length - offset)
            {
                throw new InvalidDataException("DFile 文件清单里的文件名长度不合法。");
            }

            ReadOnlySpan<byte> nameBytes = payload.Slice(offset, nameLength);
            offset += nameLength;
            if (size > (ulong)HuaweiDfileFrame.MaxFileBytes)
            {
                throw new InvalidDataException("DFile 文件清单里的文件大小超出协议表达范围。");
            }

            if (!seen.Add(id))
            {
                throw new InvalidDataException($"DFile 文件清单里重复出现文件号 {id}。");
            }

            entries.Add(new HuaweiDfileFileEntry(id, (long)size, DecodeName(nameBytes)));
        }

        return entries;
    }

    /// <summary>编码文件清单帧（每帧不超过 1400 字节，供自测与回放使用）。</summary>
    public static IEnumerable<byte[]> Encode(IReadOnlyList<HuaweiDfileFileEntry> entries, ushort transaction, int frameLimit = 1400)
    {
        var payload = new List<byte>(frameLimit);
        Reset();
        foreach (HuaweiDfileFileEntry entry in entries)
        {
            byte[] name = StrictUtf8.GetBytes(entry.Name);
            var item = new byte[12 + name.Length];
            BinaryPrimitives.WriteUInt16BigEndian(item, entry.Id);
            BinaryPrimitives.WriteUInt64BigEndian(item.AsSpan(2), (ulong)entry.Size);
            BinaryPrimitives.WriteUInt16BigEndian(item.AsSpan(10), (ushort)name.Length);
            name.CopyTo(item, 12);

            if (payload.Count > 2 && payload.Count + item.Length > frameLimit)
            {
                yield return PackCurrent();
                Reset();
            }

            payload.AddRange(item);
        }

        yield return PackCurrent();

        void Reset()
        {
            payload.Clear();
            payload.Add(0);
            payload.Add(0);
        }

        byte[] PackCurrent()
        {
            Span<byte> span = CollectionsMarshal.AsSpan(payload);
            BinaryPrimitives.WriteUInt16BigEndian(span, (ushort)entries.Count);
            return HuaweiDfileFrame.Pack(HuaweiDfileFrame.KindFileHeader, 0, 0, transaction, span);
        }
    }

    /// <summary>把字节还原成文件名；非法 UTF-8 直接被拒，不做替换字符的猜测。</summary>
    public static string DecodeName(ReadOnlySpan<byte> name)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(name);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("DFile 文件清单里的文件名不是合法 UTF-8。");
        }

        return text;
    }
}

/// <summary>
/// 带缓冲的精确读取。DFile 每帧只有一千多字节，逐帧两次 socket 读会把系统调用放大成主要开销，
/// 所以固定读一块进来慢慢分发；缓冲区只在对端真有数据时才前进。
/// </summary>
internal sealed class HuaweiFrameReader
{
    private readonly Stream stream;
    private readonly byte[] buffer;
    private int start;
    private int end;

    public HuaweiFrameReader(Stream stream, int capacity = 64 * 1024)
    {
        this.stream = stream;
        buffer = new byte[Math.Max(capacity, 4096)];
    }

    /// <summary>
    /// 读满目标区间。返回 false 表示在帧边界上对端正常关闭；若已经读到一半，
    /// 说明这一帧残缺，直接抛异常而不是把半帧当正常结束。
    /// </summary>
    public async ValueTask<bool> ReadExactAsync(Memory<byte> destination, CancellationToken token)
    {
        int filled = 0;
        while (filled < destination.Length)
        {
            if (start == end)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (read <= 0)
                {
                    if (filled == 0)
                    {
                        return false;
                    }

                    throw new EndOfStreamException("连接在数据块中间断开。");
                }

                start = 0;
                end = read;
            }

            int take = Math.Min(destination.Length - filled, end - start);
            buffer.AsMemory(start, take).CopyTo(destination.Slice(filled));
            start += take;
            filled += take;
        }

        return true;
    }
}

/// <summary>
/// 一条 DFile 连接的读取器：帧头 → 载荷，载荷缓冲区复用。
/// 调用方拿到 <see cref="Payload"/> 后必须在下一次读之前用完，这是实时解码的常规约定。
/// </summary>
public sealed class HuaweiDfileConnection
{
    private readonly Stream stream;
    private readonly HuaweiFrameReader reader;
    private readonly byte[] header = new byte[HuaweiDfileFrame.HeaderBytes];
    private readonly byte[] payload = new byte[HuaweiDfileFrame.MaxPayloadBytes];

    public HuaweiDfileConnection(Stream stream)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        reader = new HuaweiFrameReader(stream);
    }

    /// <summary>最近一次读到的帧头。</summary>
    public HuaweiDfileHeader Header { get; private set; }

    /// <summary>最近一次读到的载荷，长度等于 <see cref="HuaweiDfileHeader.Size"/>。</summary>
    public ReadOnlyMemory<byte> Payload => payload.AsMemory(0, Header.Size);

    /// <summary>读下一帧；返回 false 表示对端在帧边界上关闭了连接。</summary>
    public async ValueTask<bool> ReadAsync(CancellationToken token)
    {
        if (!await reader.ReadExactAsync(header, token).ConfigureAwait(false))
        {
            return false;
        }

        Header = HuaweiDfileHeader.Read(header);
        if (!Header.IsKnownKind)
        {
            throw new InvalidDataException($"未知的 DFile 帧类型 {Header.Kind}。");
        }

        if (Header.Size > HuaweiDfileFrame.MaxPayloadBytes)
        {
            throw new InvalidDataException($"DFile 帧载荷 {Header.Size} 字节超过上限。");
        }

        if (Header.Size > 0 &&
            !await reader.ReadExactAsync(payload.AsMemory(0, Header.Size), token).ConfigureAwait(false))
        {
            throw new EndOfStreamException("DFile 帧载荷被截断。");
        }

        return true;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken token) =>
        stream.WriteAsync(frame, token);
}
