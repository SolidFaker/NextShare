using System.Security.Cryptography;
using NextShare.HuaweiShare;

[TestClass]
public sealed class HuaweiGcmTests
{
    private static readonly byte[] Key = [.. Enumerable.Range(0, 32).Select(value => (byte)value)];

    /// <summary>
    /// 12 字节 nonce 时 .NET 自带实现和我们的实现必须逐字节一致。
    /// 这是最有力的证据：GHASH 乘法、计数器推进、标签拼接任何一处写错都会对不上。
    /// </summary>
    [TestMethod]
    public void MatchesPlatformAesGcmForShortNonce()
    {
        byte[] nonce = [.. Enumerable.Range(1, 12).Select(value => (byte)value)];
        byte[] plaintext = [.. Enumerable.Range(0, 100).Select(value => (byte)(value * 7))];
        byte[] aad = [9, 8, 7, 6, 5];

        byte[] ours = HuaweiGcm.Encrypt(Key, nonce, plaintext, aad);
        byte[] theirs = new byte[plaintext.Length + HuaweiGcm.TagBytes];
        using (var platform = new AesGcm(Key, HuaweiGcm.TagBytes))
        {
            platform.Encrypt(nonce, plaintext, theirs.AsSpan(0, plaintext.Length),
                theirs.AsSpan(plaintext.Length), aad);
        }

        CollectionAssert.AreEqual(theirs, ours);
    }

    [TestMethod]
    public void DecryptsWhatItEncryptedWithLongNonce()
    {
        // 华为分享用的是 16 字节 nonce，.NET 的 AesGcm 直接拒绝这个长度。
        byte[] nonce = [.. Enumerable.Range(20, 16).Select(value => (byte)value)];
        byte[] plaintext = [.. Enumerable.Range(0, 4097).Select(value => (byte)(value % 251))];

        byte[] packet = HuaweiGcm.Encrypt(Key, nonce, plaintext);
        byte[] roundTrip = HuaweiGcm.Decrypt(Key, nonce, packet);

        CollectionAssert.AreEqual(plaintext, roundTrip);
    }

    [TestMethod]
    public void TamperedCiphertextIsRejected()
    {
        byte[] nonce = new byte[16];
        byte[] packet = HuaweiGcm.Encrypt(Key, nonce, [1, 2, 3, 4]);
        packet[0] ^= 0x01;

        Assert.ThrowsExactly<CryptographicException>(() => HuaweiGcm.Decrypt(Key, nonce, packet));
    }

    [TestMethod]
    public void WrongNonceIsRejected()
    {
        byte[] packet = HuaweiGcm.Encrypt(Key, new byte[16], [1, 2, 3, 4]);

        Assert.ThrowsExactly<CryptographicException>(() =>
            HuaweiGcm.Decrypt(Key, [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], packet));
    }

    [TestMethod]
    public void EmptyPlaintextStillProducesTag()
    {
        byte[] packet = HuaweiGcm.Encrypt(Key, new byte[16], []);

        Assert.HasCount(HuaweiGcm.TagBytes, packet);
        Assert.IsEmpty(HuaweiGcm.Decrypt(Key, new byte[16], packet));
    }
}
