using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Retail.Transport;

namespace Retail.Server;

internal sealed class RegisterTlsEndpoint(IPAddress address, int port, X509Certificate2 serverCertificate,
    HashSet<string> allowedClientCertificates) : IDisposable
{
    internal static RegisterTlsEndpoint? Load(IConfiguration configuration, int journalPort)
    {
        var section = configuration.GetSection("RetailRegisterTls");
        if (!section.GetValue("Enabled", false)) return null;

        var port = section.GetValue("Port", 5443);
        if (port is < 1 or > 65535 || port == journalPort)
            throw new InvalidOperationException("RetailRegisterTls:Port must be a separate TCP port.");
        if (!IPAddress.TryParse(section["ListenAddress"] ?? "127.0.0.1", out var address)
            || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv4MappedToIPv6 && address.MapToIPv4().Equals(IPAddress.Any))
            throw new InvalidOperationException("RetailRegisterTls:ListenAddress must be a specific IP address.");

        var fingerprints = section.GetSection("AllowedClientSha256").GetChildren()
            .Select(child => child.Value?.Trim() ?? "").ToArray();
        if (fingerprints.Length == 0 || fingerprints.Any(value => value.Length != 64 || !value.All(char.IsAsciiHexDigit)))
            throw new InvalidOperationException("RetailRegisterTls:AllowedClientSha256 must contain exact SHA-256 leaf certificate fingerprints.");

        var path = section["ServerCertificatePath"];
        var password = section["ServerCertificatePassword"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("RetailRegisterTls requires an absolute ServerCertificatePath and a ServerCertificatePassword.");

        var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password);
        try
        {
            if (!certificate.HasPrivateKey || !TlsCertificateUsage.IsCurrentLeafFor(certificate, TlsCertificateUsage.ServerAuth))
                throw new InvalidOperationException("RetailRegisterTls requires a current server TLS leaf certificate with a private key.");
            return new RegisterTlsEndpoint(address, port, certificate, new(fingerprints, StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    internal void Listen(KestrelServerOptions options) => options.Listen(address, port, listener =>
    {
        listener.Protocols = HttpProtocols.Http2;
        listener.UseHttps(https =>
        {
            https.ServerCertificate = serverCertificate;
            https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            // Trust each explicitly provisioned leaf, independent of the OS's client CA store.
            https.ClientCertificateValidation = (certificate, _, _) =>
                TlsCertificateUsage.IsCurrentLeafFor(certificate, TlsCertificateUsage.ClientAuth)
                && allowedClientCertificates.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256));
            https.OnAuthenticate = (_, tls) => tls.AllowTlsResume = false;
        });
    });

    public void Dispose() => serverCertificate.Dispose();
}
