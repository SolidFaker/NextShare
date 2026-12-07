using System.Buffers.Binary;
using System.Text;

namespace NextShare.HuaweiShare;

/// <summary>
/// 华为分享（HarmonyOS 的 iShare / 软总线）会话帧与应用层信封的编解码。
///
/// 帧头固定 24 字节，小端：魔数 / 模块号 / 序号(u64) / 命令位 / 载荷长度。
/// 模块 8 是 JSON 控制面（打开、错误），模块 9 是 TLV 信封（能力、密钥、文件控制）。
///
/// 变长整数是「最高位标记最后一字节」的七位分组，与 protobuf 的续位语义正好相反，
/// 所以不能互相套用——这一点弄反会让整个报文错位，且不报错。
/// </summary>
public static class HuaweiProtocol
{
    public const uint Magic = 0xBABEFACE;
    public const int HeaderBytes = 24;
    public const int ModuleJson = 8;
    public const int ModuleEnvelope = 9;
    public const int CommandRequest = 0;
    public const int CommandResponse = 1;
    public const int MaxPayloadBytes = 4 * 1024 * 1024;

    /// <summary>信封里不随报文变化的两个固定协议号。</summary>
    public const int EnvelopeVersion = 1;
    public const int EnvelopeProtocol = 101;

    /// <summary>信封的安全模式：明文 / AES-GCM / RSA 包裹。</summary>
    public const int SecurityPlaintext = 0;
    public const int SecurityAes = 2;
    public const int SecurityRsa = 3;

    /// <summary>十六进制设备指纹的宽度；它出现在每一个信封的开头。</summary>
    public const int FingerprintChars = 16;

    public sealed record Frame(int Module, ulong Sequence, int Command, byte[] Payload);

    public static byte[] BuildFrame(int module, ulong sequence, int command, ReadOnlySpan<byte> payload)
    {
        byte[] buffer = new byte[HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0), Magic);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), module);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8), sequence);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16), command);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(20), payload.Length);
        payload.CopyTo(buffer.AsSpan(HeaderBytes));
        return buffer;
    }

    /// <summary>
    /// 阻塞读一整帧。超时或对端关闭返回 null——握手阶段对端随时会放弃，
    /// 这不是错误，调用方只需要收尾。
    /// </summary>
    public static Frame? ReadFrame(Stream stream, TimeSpan timeout)
    {
        byte[] header = new byte[HeaderBytes];
        if (!ReadExactly(stream, header, timeout))
        {
            return null;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0));
        if (magic != Magic)
        {
            throw new InvalidDataException($"会话帧魔数不符：0x{magic:X8}。");
        }

        int module = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8));
        int command = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
        if (length is < 0 or > MaxPayloadBytes)
        {
            throw new InvalidDataException($"会话帧长度不合理：{length}。");
        }

        byte[] payload = new byte[length];
        if (!ReadExactly(stream, payload, timeout))
        {
            return null;
        }

        return new Frame(module, sequence, command, payload);
    }

    private static bool ReadExactly(Stream stream, byte[] buffer, TimeSpan timeout)
    {
        int filled = 0;
        while (filled < buffer.Length)
        {
            int read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read <= 0)
            {
                return false;
            }

            filled += read;
        }

        return true;
    }

    public static void WriteVarint(List<byte> target, int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        while (value >= 128)
        {
            target.Add((byte)(value & 0x7F));
            value >>= 7;
        }

        target.Add((byte)(value | 0x80));
    }

    public static int ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        int value = 0;
        for (int shift = 0; shift < 28; shift += 7)
        {
            if (offset >= data.Length)
            {
                throw new FormatException("变长整数被截断。");
            }

            byte current = data[offset++];
            value |= (current & 0x7F) << shift;
            if ((current & 0x80) != 0)
            {
                return value;
            }
        }

        throw new FormatException("变长整数过长。");
    }

    public static byte[] Tlv(int tag, ReadOnlySpan<byte> value)
    {
        var buffer = new List<byte>(value.Length + 8);
        WriteVarint(buffer, tag);
        WriteVarint(buffer, value.Length);
        buffer.AddRange(value);
        return [.. buffer];
    }

    /// <summary>取出数据项，并确认它就是期望的标签且正好占满整个区间。</summary>
    public static ReadOnlySpan<byte> UnwrapTlv(ReadOnlySpan<byte> data, int expectedTag)
    {
        int offset = 0;
        int tag = ReadVarint(data, ref offset);
        int length = ReadVarint(data, ref offset);
        if (tag != expectedTag)
        {
            throw new FormatException($"期望标签 {expectedTag}，实际 {tag}。");
        }

        if (length != data.Length - offset)
        {
            throw new FormatException("数据项长度与声明不符。");
        }

        return data[offset..];
    }

    /// <summary>
    /// 解析应用层信封，返回安全模式与正文。附加数据（安全模式下是 nonce 等）由调用方按模式取用。
    /// </summary>
    public static Envelope ParseEnvelope(ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> metadata)
    {
        if (payload.Length < FingerprintChars)
        {
            throw new FormatException("信封太短。");
        }

        ReadOnlySpan<byte> fingerprint = payload[..FingerprintChars];
        int offset = FingerprintChars;
        int version = ReadVarint(payload, ref offset);
        int protocol = ReadVarint(payload, ref offset);
        int mode = ReadVarint(payload, ref offset);
        int metadataLength = ReadVarint(payload, ref offset);
        if (version != EnvelopeVersion || protocol != EnvelopeProtocol)
        {
            throw new FormatException($"不支持的信封版本 {version}/{protocol}。");
        }

        if (metadataLength > payload.Length - offset)
        {
            throw new FormatException("信封附加数据被截断。");
        }

        metadata = payload.Slice(offset, metadataLength);
        offset += metadataLength;
        int bodyLength = ReadVarint(payload, ref offset);
        if (bodyLength != payload.Length - offset)
        {
            throw new FormatException("信封正文长度与声明不符。");
        }

        return new Envelope(fingerprint.ToArray(), mode, payload[offset..].ToArray());
    }

    public sealed record Envelope(byte[] Fingerprint, int SecurityMode, byte[] Body);

    /// <summary>
    /// 构造信封。附加数据只在 AES 模式下有内容（nonce）。
    /// </summary>
    public static byte[] BuildEnvelope(ReadOnlySpan<byte> fingerprint, int securityMode,
        ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> body)
    {
        var buffer = new List<byte>(body.Length + metadata.Length + 40);
        buffer.AddRange(fingerprint);
        WriteVarint(buffer, EnvelopeVersion);
        WriteVarint(buffer, EnvelopeProtocol);
        WriteVarint(buffer, securityMode);
        WriteVarint(buffer, metadata.Length);
        buffer.AddRange(metadata);
        WriteVarint(buffer, body.Length);
        buffer.AddRange(body);
        return [.. buffer];
    }

    /// <summary>控制面 JSON 的载荷以 NUL 结尾，解析前要剪掉。</summary>
    public static string DecodeJsonPayload(ReadOnlySpan<byte> payload)
    {
        int end = payload.Length;
        while (end > 0 && payload[end - 1] == 0)
        {
            end--;
        }

        return Encoding.UTF8.GetString(payload[..end]);
    }

    public static byte[] EncodeJsonPayload(string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        byte[] payload = new byte[body.Length + 1];
        body.CopyTo(payload, 0);
        return payload;
    }
}
