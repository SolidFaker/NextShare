using NextShare.Core.Security;

[TestClass]
public sealed class PairingPinTests
{
    [TestMethod]
    public void GeneratedPinHasSixDigits()
    {
        string pin = PairingPin.GenerateCode();

        Assert.AreEqual(6, pin.Length);
        Assert.IsTrue(pin.All(char.IsDigit));
    }

    [TestMethod]
    public void ProofMatchesCrossPlatformVector()
    {
        byte[] certificate = { 0, 1, 2, 253, 254, 255 };
        byte[] nonce = Enumerable.Range(0, 32).Select(index => (byte)index).ToArray();

        string proof = PairingPin.ComputeProof("123456", certificate, nonce);

        // 该向量由 .NET 的 Rfc2898DeriveBytes.Pbkdf2 独立算出，
        // HarmonyOS 端必须得到同一结果，否则两端无法配对。
        Assert.AreEqual("94c70163f582913ed1f81e6073469784ad1f406c22da94798842a618c9f1f085", proof);
        Assert.IsTrue(PairingPin.Verify("123456", certificate, nonce, proof));
        Assert.IsFalse(PairingPin.Verify("654321", certificate, nonce, proof));
    }

    [TestMethod]
    public void DerivedKeyIsStretchedAndBoundToCertificate()
    {
        byte[] certificate = { 0, 1, 2, 253, 254, 255 };
        byte[] otherCertificate = { 9, 8, 7 };

        byte[] key = PairingPin.DeriveKey("123456", certificate);
        byte[] sameKey = PairingPin.DeriveKey("123456", certificate);
        byte[] otherKey = PairingPin.DeriveKey("123456", otherCertificate);

        Assert.HasCount(PairingPin.DerivedKeyBytes, key);
        CollectionAssert.AreEqual(key, sameKey);
        CollectionAssert.AreNotEqual(key, otherKey);

        // 不得退化成对 PIN 的单轮哈希。
        byte[] legacy = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("NextSharePIN:123456"));
        CollectionAssert.AreNotEqual(legacy, key);
    }

    [TestMethod]
    public void SameProofForSamePinIsRejectedWhenPinIsWrongByOneDigit()
    {
        byte[] certificate = { 0, 1, 2, 253, 254, 255 };
        byte[] nonce = Enumerable.Range(0, 32).Select(index => (byte)index).ToArray();
        string proof = PairingPin.ComputeProof("123456", certificate, nonce);

        Assert.IsFalse(PairingPin.Verify("123457", certificate, nonce, proof));
        Assert.IsFalse(PairingPin.Verify("123456", certificate, nonce, proof.ToUpperInvariant() + "00"));
        Assert.IsFalse(PairingPin.Verify("123456", certificate, nonce, null));
    }
}
