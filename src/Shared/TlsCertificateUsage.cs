using System.Security.Cryptography.X509Certificates;

namespace Retail.Transport;

internal static class TlsCertificateUsage
{
    internal const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    internal const string ClientAuth = "1.3.6.1.5.5.7.3.2";

    internal static bool IsCurrentLeafFor(X509Certificate2 certificate, string usage)
    {
        var now = DateTime.UtcNow;
        return certificate.NotBefore.ToUniversalTime() <= now && now < certificate.NotAfter.ToUniversalTime()
            && !certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => extension.CertificateAuthority)
            && certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(extension =>
                extension.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(oid => oid.Value == usage))
            && certificate.Extensions.OfType<X509KeyUsageExtension>().All(extension =>
                extension.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature));
    }
}
