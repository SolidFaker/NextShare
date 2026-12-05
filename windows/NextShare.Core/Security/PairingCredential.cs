using System.Security.Cryptography;
using System.Text;

namespace NextShare.Core.Security;

public static class PairingCredential
{
    private static readonly byte[] ProofContext = Encoding.UTF8.GetBytes("NextShareResume:");

    public static string Issue()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    public static string ComputeProof(string credential, byte[] nonce)
    {
        byte[] key = Convert.FromBase64String(credential);
        if (key.Length != 32)
        {
            throw new ArgumentException("The pairing credential must contain 32 bytes.", nameof(credential));
        }

        byte[] challenge = new byte[ProofContext.Length + nonce.Length];
        ProofContext.CopyTo(challenge, 0);
        nonce.CopyTo(challenge, ProofContext.Length);
        using var hmac = new HMACSHA256(key);
        return Convert.ToHexString(hmac.ComputeHash(challenge)).ToLowerInvariant();
    }

    public static bool Verify(string? credential, byte[] nonce, string? presentedProof)
    {
        if (credential is null || presentedProof is null || presentedProof.Length != 64)
        {
            return false;
        }

        try
        {
            byte[] expected = Convert.FromHexString(ComputeProof(credential, nonce));
            return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(presentedProof));
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return false;
        }
    }
}
