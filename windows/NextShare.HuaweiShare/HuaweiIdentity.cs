using System.Security.Cryptography;
using System.Text;

namespace NextShare.HuaweiShare;

/// <summary>
/// 本机在华为分享里的身份。
///
/// 手机认的是「一台固定的接收方」：标识由 RSA 公钥派生，重启后必须保持不变，
/// 否则手机每次都会把它当成新设备重新询问。私钥只留在本机，绝不外发。
/// </summary>
public sealed class HuaweiIdentity : IDisposable
{
    private const string IdentityFileName = "huawei-identity.pem";
    private const string NodeIdLabel = "NextShare META_NODE_ID\0";

    private readonly RSA key;

    private HuaweiIdentity(RSA key, byte[] publicDer)
    {
        this.key = key;
        PublicDer = publicDer;

        byte[] digest = KeyDigest(publicDer);
        DeviceId = Convert.ToHexString(digest.AsSpan(0, 6));
        Fingerprint = Convert.ToHexString(digest.AsSpan(0, 8));
    }

    /// <summary>设备标识，发给手机的就是这一串（12 位十六进制）。</summary>
    public string DeviceId { get; }

    /// <summary>信封开头的 16 位指纹。</summary>
    public string Fingerprint { get; }

    public byte[] PublicDer { get; }

    public static HuaweiIdentity Load(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, IdentityFileName);
        RSA key;
        if (File.Exists(path))
        {
            key = RSA.Create();
            key.ImportFromPem(File.ReadAllText(path));
        }
        else
        {
            key = RSA.Create(2048);
            string pem = key.ExportPkcs8PrivateKeyPem();
            // 先写临时文件再换名：中途崩溃不会留下半截私钥。
            string temp = path + ".tmp";
            File.WriteAllText(temp, pem);
            File.Move(temp, path, overwrite: true);
        }

        byte[] der = key.ExportSubjectPublicKeyInfo();
        return new HuaweiIdentity(key, der);
    }

    /// <summary>本机在 MetaNode 里的稳定标识（64 位十六进制），与设备标识同源。</summary>
    public string NodeId()
    {
        byte[] digest = HMACSHA256.HashData(PublicDer.AsSpan(0, 16),
            [.. Encoding.UTF8.GetBytes(NodeIdLabel), .. PublicDer]);
        return Convert.ToHexString(digest);
    }

    /// <summary>用私钥解开手机发来的 RSA-OAEP(SHA-256) 挑战。</summary>
    public byte[] DecryptChallenge(byte[] ciphertext)
    {
        return key.Decrypt(ciphertext, RSAEncryptionPadding.OaepSHA256);
    }

    /// <summary>用对端公钥包裹会话密钥材料。</summary>
    public static byte[] EncryptTo(byte[] peerPublicDer, byte[] plaintext)
    {
        using RSA peer = RSA.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublicDer, out _);
        return peer.Encrypt(plaintext, RSAEncryptionPadding.OaepSHA256);
    }

    public static byte[] ParsePublicKey(ReadOnlySpan<byte> der)
    {
        using RSA peer = RSA.Create();
        peer.ImportSubjectPublicKeyInfo(der, out int read);
        if (read != der.Length)
        {
            throw new FormatException("公钥数据尾部有多余字节。");
        }

        return der.ToArray();
    }

    /// <summary>HMAC-SHA256(密钥 = 公钥前 16 字节, 消息 = 整段公钥)。</summary>
    private static byte[] KeyDigest(byte[] publicDer)
    {
        return HMACSHA256.HashData(publicDer.AsSpan(0, 16), publicDer);
    }

    public void Dispose()
    {
        key.Dispose();
    }
}
