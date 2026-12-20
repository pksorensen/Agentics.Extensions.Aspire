using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AIPlatform.Emulator;

// Only the public CA leaves the process. A fresh CA and localhost leaf are issued on every run.
internal static class PlanHttps
{
    internal static X509Certificate2 Create(string path)
    {
        using var rootKey = RSA.Create(2048);
        var root = new CertificateRequest("CN=Local seat plans", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        root.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var ca = root.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(8));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var leaf = request.Create(ca, now.AddMinutes(-1), now.AddDays(7), RandomNumberGenerator.GetBytes(16));
        File.WriteAllText(path, ca.ExportCertificatePem());
        return leaf.CopyWithPrivateKey(key);
    }
}
