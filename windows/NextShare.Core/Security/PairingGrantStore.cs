using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NextShare.Core.Security;

public sealed class PairingGrantStore
{
    private sealed record SavedGrant(string Fingerprint, string ProtectedCredential);

    private readonly string path;

    public PairingGrantStore(string? path = null)
    {
        this.path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NextShare", "paired-grant.json");
    }

    public string? Load(string fingerprint)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var saved = JsonSerializer.Deserialize<SavedGrant>(File.ReadAllText(path));
            if (saved is null || saved.Fingerprint != fingerprint)
            {
                return null;
            }

            byte[] plaintext = SecretProtector.Unprotect(Convert.FromBase64String(saved.ProtectedCredential));
            string credential = Encoding.UTF8.GetString(plaintext);
            return PairingCredential.ComputeProof(credential, new byte[32]).Length == 64 ? credential : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or FormatException or ArgumentException or CryptographicException)
        {
            return null;
        }
    }

    public void Save(string fingerprint, string credential)
    {
        PairingCredential.ComputeProof(credential, new byte[32]);
        byte[] protectedCredential = SecretProtector.Protect(Encoding.UTF8.GetBytes(credential));
        string json = JsonSerializer.Serialize(new SavedGrant(fingerprint, Convert.ToBase64String(protectedCredential)));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, json);
        File.Move(temporaryPath, path, true);
    }

    public void Delete()
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static class SecretProtector
    {
        public static byte[] Protect(byte[] plaintext)
        {
            return Transform(plaintext, true);
        }

        public static byte[] Unprotect(byte[] encrypted)
        {
            return Transform(encrypted, false);
        }

        private static byte[] Transform(byte[] input, bool encrypt)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Credential persistence requires Windows DPAPI.");
            }

            var nativeInput = new DataBlob
            {
                Size = input.Length,
                Data = Marshal.AllocHGlobal(input.Length)
            };
            try
            {
                Marshal.Copy(input, 0, nativeInput.Data, input.Length);
                bool succeeded = encrypt
                    ? CryptProtectData(ref nativeInput, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1,
                        out DataBlob nativeOutput)
                    : CryptUnprotectData(ref nativeInput, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1,
                        out nativeOutput);
                if (!succeeded)
                {
                    throw new CryptographicException($"Windows DPAPI operation failed ({Marshal.GetLastWin32Error()}).");
                }

                try
                {
                    byte[] output = new byte[nativeOutput.Size];
                    Marshal.Copy(nativeOutput.Data, output, 0, output.Length);
                    return output;
                }
                finally
                {
                    Marshal.FreeHGlobal(nativeOutput.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(nativeInput.Data);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("Crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(ref DataBlob data, string? description, IntPtr optionalEntropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob protectedData);

        [DllImport("Crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(ref DataBlob data, IntPtr description, IntPtr optionalEntropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob plaintext);
    }
}
