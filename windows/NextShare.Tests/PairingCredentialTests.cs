using NextShare.Core.Security;

[TestClass]
public sealed class PairingCredentialTests
{
    [TestMethod]
    public void IssuedCredentialsAreRandomAndProofDependsOnNonce()
    {
        string first = PairingCredential.Issue();
        string second = PairingCredential.Issue();
        byte[] nonce = Enumerable.Range(0, 32).Select(index => (byte)index).ToArray();
        byte[] otherNonce = nonce.Select(value => (byte)(value ^ 0xff)).ToArray();

        Assert.AreNotEqual(first, second);
        Assert.HasCount(32, Convert.FromBase64String(first));
        Assert.IsTrue(PairingCredential.Verify(first, nonce, PairingCredential.ComputeProof(first, nonce)));
        Assert.IsFalse(PairingCredential.Verify(first, otherNonce, PairingCredential.ComputeProof(first, nonce)));
        Assert.IsFalse(PairingCredential.Verify(second, nonce, PairingCredential.ComputeProof(first, nonce)));
        Assert.IsFalse(PairingCredential.Verify(first, nonce, "not-a-proof"));
    }

    [TestMethod]
    public void GrantIsProtectedAndBoundToFingerprint()
    {
        string path = Path.Combine(Path.GetTempPath(), $"NextShare-test-{Guid.NewGuid():N}.json");
        string credential = PairingCredential.Issue();
        try
        {
            var store = new PairingGrantStore(path);
            store.Save("fingerprint-a", credential);

            Assert.AreEqual(credential, store.Load("fingerprint-a"));
            Assert.IsNull(store.Load("fingerprint-b"));
            Assert.IsFalse(File.ReadAllText(path).Contains(credential, StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
