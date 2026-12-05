using System.Security.Cryptography;
using System.Text;

namespace NextShare.Core.Security;

public static class PairingPin
{
    /// <summary>
    /// 派生时混入的域分隔符。把 KDF 版本与旧实现隔开：即使 PIN 与证书相同，
    /// v2 派生出的密钥也与 v1 的单轮 SHA-256 完全无关。
    /// </summary>
    private static readonly byte[] DerivationContext = Encoding.UTF8.GetBytes("NextSharePIN-v2:");

    /// <summary>
    /// PBKDF2 迭代次数。配对只在首次进行，取值在移动端耗时（约几十毫秒）与
    /// 离线爆破成本之间折中；需与 HarmonyOS 端保持一致。
    /// </summary>
    public const int DerivationIterations = 100_000;

    /// <summary>派生密钥的字节长度。</summary>
    public const int DerivedKeyBytes = 32;

    public static string GenerateCode()
    {
        return RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6");
    }

    /// <summary>
    /// 由 6 位 PIN 与设备证书派生 HMAC 密钥。
    /// <para>
    /// 直接对 PIN 做单轮哈希时，6 位数字只有 10^6 的密钥空间，截获一条 proof
    /// 即可离线瞬间穷举完。这里改用 PBKDF2-HMAC-SHA256 加盐拉伸，盐绑定设备证书，
    /// 使攻击者既无法预计算、也必须为每个候选 PIN 付出完整迭代代价。
    /// </para>
    /// </summary>
    public static byte[] DeriveKey(string pin, byte[] certificateDer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        ArgumentNullException.ThrowIfNull(certificateDer);

        byte[] salt = SHA256.HashData(Combine(DerivationContext, certificateDer));
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, DerivationIterations,
            HashAlgorithmName.SHA256, DerivedKeyBytes);
    }

    /// <summary>
    /// 计算 PIN 证明：把 PIN、服务端证书与本轮 nonce 三者绑在一起。
    /// 中途人用自己的证书终结 TLS 只能得到针对它自己证书的 proof，
    /// 拿去对真服务器出示必然失败。
    /// </summary>
    public static string ComputeProof(string pin, byte[] certificateDer, byte[] nonce)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        byte[] key = DeriveKey(pin, certificateDer);
        byte[] message = Combine(certificateDer, nonce);
        return Convert.ToHexString(HMACSHA256.HashData(key, message)).ToLowerInvariant();
    }

    public static bool Verify(string pin, byte[] certificateDer, byte[] nonce, string? presentedProof)
    {
        if (presentedProof is null || presentedProof.Length != 64)
        {
            return false;
        }

        byte[] actual;
        try
        {
            actual = Convert.FromHexString(presentedProof);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] expected = Convert.FromHexString(ComputeProof(pin, certificateDer, nonce));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static byte[] Combine(byte[] first, byte[] second)
    {
        byte[] combined = new byte[first.Length + second.Length];
        Buffer.BlockCopy(first, 0, combined, 0, first.Length);
        Buffer.BlockCopy(second, 0, combined, first.Length, second.Length);
        return combined;
    }
}
