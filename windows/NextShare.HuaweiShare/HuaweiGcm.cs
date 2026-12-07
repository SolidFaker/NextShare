using System.Security.Cryptography;

namespace NextShare.HuaweiShare;

/// <summary>
/// AES-GCM，支持任意长度 IV。
///
/// .NET 的 <see cref="AesGcm"/> 只接受 12 字节 nonce，而华为分享用的是 16 字节，
/// 硬套会直接抛异常。这里按 GCM 规范自己拼：H = E(K,0)，J0 由 GHASH 求出，
/// 计数器从 inc32(J0) 开始，认证标签覆盖「附加数据 + 密文 + 各自长度」。
/// </summary>
public static class HuaweiGcm
{
    private const int BlockBytes = 16;
    public const int TagBytes = 16;

    public static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        using Aes aes = CreateCipher(key);
        byte[] h = EncryptBlock(aes, new byte[BlockBytes]);
        byte[] j0 = ComputeJ0(h, nonce);

        byte[] ciphertext = new byte[plaintext.Length];
        ApplyCounter(aes, j0, plaintext, ciphertext);

        byte[] tag = ComputeTag(aes, h, j0, associatedData, ciphertext);
        byte[] result = new byte[ciphertext.Length + TagBytes];
        ciphertext.CopyTo(result, 0);
        tag.CopyTo(result, ciphertext.Length);
        return result;
    }

    /// <summary>解密并校验标签；标签不符抛 <see cref="CryptographicException"/>。</summary>
    public static byte[] Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertextWithTag, ReadOnlySpan<byte> associatedData = default)
    {
        if (ciphertextWithTag.Length < TagBytes)
        {
            throw new CryptographicException("密文长度不足。");
        }

        ReadOnlySpan<byte> ciphertext = ciphertextWithTag[..^TagBytes];
        ReadOnlySpan<byte> expected = ciphertextWithTag[^TagBytes..];

        using Aes aes = CreateCipher(key);
        byte[] h = EncryptBlock(aes, new byte[BlockBytes]);
        byte[] j0 = ComputeJ0(h, nonce);
        byte[] actual = ComputeTag(aes, h, j0, associatedData, ciphertext);
        // 定长比较，避免通过耗时差异泄露标签前缀。
        if (!CryptographicOperations.FixedTimeEquals(actual, expected.ToArray()))
        {
            throw new CryptographicException("认证标签不匹配。");
        }

        byte[] plaintext = new byte[ciphertext.Length];
        ApplyCounter(aes, j0, ciphertext, plaintext);
        return plaintext;
    }

    private static Aes CreateCipher(ReadOnlySpan<byte> key)
    {
        Aes aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key.ToArray();
        return aes;
    }

    private static byte[] EncryptBlock(Aes aes, byte[] block)
    {
        using ICryptoTransform transform = aes.CreateEncryptor();
        return transform.TransformFinalBlock(block, 0, BlockBytes);
    }

    private static byte[] ComputeJ0(byte[] h, ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length == 12)
        {
            byte[] j0 = new byte[BlockBytes];
            nonce.CopyTo(j0);
            j0[15] = 1;
            return j0;
        }

        // 非 96 位 IV：J0 = GHASH(H, IV ‖ 填充 ‖ 64 位零 ‖ 64 位 IV 比特长度)
        int padded = (nonce.Length + BlockBytes - 1) / BlockBytes * BlockBytes;
        byte[] material = new byte[padded + BlockBytes];
        nonce.CopyTo(material);
        long bitLength = (long)nonce.Length * 8;
        for (int index = 0; index < 8; index++)
        {
            material[padded + BlockBytes - 1 - index] = (byte)(bitLength >> (8 * index));
        }

        return GHash(h, material);
    }

    private static void ApplyCounter(Aes aes, byte[] j0, ReadOnlySpan<byte> input, Span<byte> output)
    {
        byte[] counter = (byte[])j0.Clone();
        byte[] keystream = new byte[BlockBytes];
        int offset = 0;
        while (offset < input.Length)
        {
            IncrementCounter(counter);
            byte[] block = EncryptBlock(aes, counter);
            block.CopyTo(keystream, 0);
            int take = Math.Min(BlockBytes, input.Length - offset);
            for (int index = 0; index < take; index++)
            {
                output[offset + index] = (byte)(input[offset + index] ^ keystream[index]);
            }

            offset += take;
        }
    }

    /// <summary>只递增低 32 位计数器，高 96 位保持不动。</summary>
    private static void IncrementCounter(byte[] counter)
    {
        for (int index = BlockBytes - 1; index >= BlockBytes - 4; index--)
        {
            counter[index]++;
            if (counter[index] != 0)
            {
                break;
            }
        }
    }

    private static byte[] ComputeTag(Aes aes, byte[] h, byte[] j0, ReadOnlySpan<byte> associatedData,
        ReadOnlySpan<byte> ciphertext)
    {
        int aadBlocks = (associatedData.Length + BlockBytes - 1) / BlockBytes;
        int dataBlocks = (ciphertext.Length + BlockBytes - 1) / BlockBytes;
        byte[] material = new byte[(aadBlocks + dataBlocks) * BlockBytes + BlockBytes];
        associatedData.CopyTo(material);
        ciphertext.CopyTo(material.AsSpan(aadBlocks * BlockBytes));

        int lengthOffset = material.Length - BlockBytes;
        WriteInt64BigEndian(material.AsSpan(lengthOffset), (long)associatedData.Length * 8);
        WriteInt64BigEndian(material.AsSpan(lengthOffset + 8), (long)ciphertext.Length * 8);

        byte[] hash = GHash(h, material);
        byte[] mask = EncryptBlock(aes, j0);
        byte[] tag = new byte[TagBytes];
        for (int index = 0; index < TagBytes; index++)
        {
            tag[index] = (byte)(hash[index] ^ mask[index]);
        }

        return tag;
    }

    private static void WriteInt64BigEndian(Span<byte> target, long value)
    {
        for (int index = 0; index < 8; index++)
        {
            target[index] = (byte)(value >> (56 - 8 * index));
        }
    }

    private static byte[] GHash(byte[] h, ReadOnlySpan<byte> data)
    {
        byte[] y = new byte[BlockBytes];
        for (int offset = 0; offset + BlockBytes <= data.Length; offset += BlockBytes)
        {
            for (int index = 0; index < BlockBytes; index++)
            {
                y[index] ^= data[offset + index];
            }

            y = Multiply(y, h);
        }

        return y;
    }

    /// <summary>GF(2^128) 乘法，采用 GCM 的反射（最低位优先）约定。</summary>
    private static byte[] Multiply(byte[] x, byte[] y)
    {
        byte[] z = new byte[BlockBytes];
        byte[] v = (byte[])x.Clone();
        for (int bit = 0; bit < 128; bit++)
        {
            if (((y[bit >> 3] >> (7 - (bit & 7))) & 1) != 0)
            {
                for (int index = 0; index < BlockBytes; index++)
                {
                    z[index] ^= v[index];
                }
            }

            bool lowBit = (v[15] & 1) != 0;
            for (int index = 15; index > 0; index--)
            {
                v[index] = (byte)((v[index] >> 1) | (v[index - 1] << 7));
            }

            v[0] >>= 1;
            if (lowBit)
            {
                v[0] ^= 0xE1;
            }
        }

        return z;
    }
}
