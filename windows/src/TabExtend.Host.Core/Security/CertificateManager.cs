using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TabExtend.Host.Core.Security;

public sealed class CertificateManager
{
    private readonly string _pfxPath;

    public CertificateManager(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _pfxPath = Path.Combine(dataDirectory, "host_identity.pfx");
    }

    public X509Certificate2 GetOrCreateCertificate(string hostName)
    {
        if (File.Exists(_pfxPath))
        {
            try
            {
                var loaded = X509CertificateLoader.LoadPkcs12FromFile(
                    _pfxPath,
                    password: null,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                if (loaded.NotAfter > DateTimeOffset.UtcNow.AddDays(30))
                    return loaded;
                loaded.Dispose();
            }
            catch
            {
                // Regenerate corrupt/unreadable certificate.
            }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(
            $"CN=TabExtend-{SanitizeCn(hostName)}",
            ecdsa,
            HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement,
            critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], // Server Authentication
            critical: false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(hostName);
        san.AddDnsName("localhost");
        san.AddIpAddress(System.Net.IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());

        using var ephemeral = req.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(5));

        byte[] pfxBytes = ephemeral.Export(X509ContentType.Pfx);
        File.WriteAllBytes(_pfxPath, pfxBytes);

        return X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            password: null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    public static string GetSha256Fingerprint(X509Certificate2 cert)
    {
        byte[] hash = SHA256.HashData(cert.RawData);
        return Convert.ToHexString(hash);
    }

    private static string SanitizeCn(string value)
    {
        Span<char> buf = stackalloc char[Math.Min(value.Length, 48)];
        int idx = 0;
        foreach (char c in value)
        {
            if (idx >= buf.Length) break;
            buf[idx++] = char.IsLetterOrDigit(c) || c == '-' ? c : '-';
        }
        return idx == 0 ? "Host" : new string(buf[..idx]);
    }
}
