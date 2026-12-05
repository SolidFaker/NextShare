using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NextShare.Core.Security;

public sealed class EphemeralServerCertificate : IDisposable
{
    private const string IdentityStoreName = "NextShare";

    private EphemeralServerCertificate(X509Certificate2 certificate, bool isPersistent)
    {
        Certificate = certificate;
        IsPersistent = isPersistent;
        Pem = new string(PemEncoding.Write("CERTIFICATE", certificate.RawData)) + "\n";
        Fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
    }

    public X509Certificate2 Certificate { get; }
    public string Pem { get; }
    public string Fingerprint { get; }
    public bool IsPersistent { get; }

    public static EphemeralServerCertificate Create()
    {
        try
        {
            using var store = new X509Store(IdentityStoreName, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var existing = store.Certificates.OfType<X509Certificate2>()
                .Where(certificate => certificate.HasPrivateKey && certificate.Subject == "CN=NextShare" &&
                    certificate.NotBefore <= DateTime.UtcNow && certificate.NotAfter > DateTime.UtcNow)
                .OrderByDescending(certificate => certificate.NotBefore)
                .FirstOrDefault();
            return existing is null ? Generate(store) : new EphemeralServerCertificate(existing, true);
        }
        catch (CryptographicException)
        {
            return Generate(null);
        }
    }

    private static EphemeralServerCertificate Generate(X509Store? store)
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=NextShare", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        var usages = new OidCollection { new("1.3.6.1.5.5.7.3.1") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));

        var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
        subjectAlternativeNames.AddDnsName("localhost");
        subjectAlternativeNames.AddIpAddress(IPAddress.Loopback);
        subjectAlternativeNames.AddIpAddress(IPAddress.IPv6Loopback);
        foreach (IPAddress address in GetLocalIPv4Addresses())
        {
            subjectAlternativeNames.AddIpAddress(address);
        }

        request.CertificateExtensions.Add(subjectAlternativeNames.Build());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 generated = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        byte[] pfx = generated.Export(X509ContentType.Pfx);
        if (store is not null)
        {
            X509Certificate2? persistent = null;
            try
            {
                persistent = X509CertificateLoader.LoadPkcs12(pfx, null,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.UserKeySet);
                store.Add(persistent);
                return new EphemeralServerCertificate(persistent, true);
            }
            catch (CryptographicException)
            {
                persistent?.Dispose();
            }
        }

        return new EphemeralServerCertificate(X509CertificateLoader.LoadPkcs12(pfx, null,
            X509KeyStorageFlags.EphemeralKeySet), false);
    }

    public static IReadOnlyList<IPAddress> GetLocalIPv4Addresses()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName())
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                .OrderBy(address => address.ToString(), StringComparer.Ordinal)
                .ToArray();
        }
        catch (SocketException)
        {
            return Array.Empty<IPAddress>();
        }
    }

    public void Dispose()
    {
        Certificate.Dispose();
    }
}
