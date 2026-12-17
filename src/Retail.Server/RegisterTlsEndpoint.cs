using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Retail.Server.Access;
using Retail.Transport;

namespace Retail.Server;

internal sealed class RegisterTlsEndpoint(IPAddress address, int port, X509Certificate2 serverCertificate,
    HashSet<string> allowedClientCertificates, RegisterPinCertificatePolicy pinCertificatePolicy) : IDisposable
{
    internal RegisterPinCertificatePolicy PinCertificatePolicy => pinCertificatePolicy;

    internal static RegisterTlsEndpoint? Load(IConfiguration configuration, int journalPort)
    {
        var section = configuration.GetSection("RetailRegisterTls");
        var bindPin = section.GetValue("BindPinToRegister", false);
        var bindSessions = section.GetValue("BindRegisterSessionsToCertificate", false);
        if (bindSessions && !bindPin)
            throw new InvalidOperationException("RetailRegisterTls:BindRegisterSessionsToCertificate requires BindPinToRegister.");
        var pinBindings = section.GetSection("PinBindings").GetChildren().ToArray();
        if (!bindPin && pinBindings.Length != 0)
            throw new InvalidOperationException("RetailRegisterTls:PinBindings requires BindPinToRegister.");
        if (!section.GetValue("Enabled", false))
        {
            if (bindPin) throw new InvalidOperationException("RetailRegisterTls:BindPinToRegister requires Enabled.");
            return null;
        }

        var port = section.GetValue("Port", 5443);
        if (port is < 1 or > 65535 || port == journalPort)
            throw new InvalidOperationException("RetailRegisterTls:Port must be a separate TCP port.");
        if (!IPAddress.TryParse(section["ListenAddress"] ?? "127.0.0.1", out var address)
            || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv4MappedToIPv6 && address.MapToIPv4().Equals(IPAddress.Any))
            throw new InvalidOperationException("RetailRegisterTls:ListenAddress must be a specific IP address.");

        var fingerprints = section.GetSection("AllowedClientSha256").GetChildren()
            .Select(child => child.Value?.Trim() ?? "").ToArray();
        Dictionary<string, Guid> registersByFingerprint = new(StringComparer.OrdinalIgnoreCase);
        HashSet<Guid> boundRegisters = [];
        if (bindPin)
        {
            if (fingerprints.Length != 0 || pinBindings.Length == 0)
                throw new InvalidOperationException("RetailRegisterTls:BindPinToRegister requires PinBindings instead of AllowedClientSha256.");

            foreach (var binding in pinBindings)
            {
                if (!Guid.TryParseExact(binding["RegisterId"], "D", out var register) || register == Guid.Empty
                    || !boundRegisters.Add(register))
                    throw new InvalidOperationException("RetailRegisterTls:PinBindings requires a different valid register UUID on each entry.");

                var clientSection = binding.GetSection("ClientSha256");
                var clients = clientSection.GetChildren().Select(child => child.Value?.Trim() ?? "").ToArray();
                var blocked = binding.GetValue("Blocked", false);
                if (clientSection.Value is not null || (blocked ? clients.Length != 0 : clients.Length == 0))
                    throw new InvalidOperationException("RetailRegisterTls:PinBindings requires a list of SHA-256 fingerprints or Blocked=true, not both.");

                foreach (var fingerprint in clients)
                {
                    if (!ValidFingerprint(fingerprint) || !registersByFingerprint.TryAdd(fingerprint, register))
                        throw new InvalidOperationException("RetailRegisterTls:PinBindings requires distinct SHA-256 leaf certificate fingerprints.");
                }
            }
            fingerprints = registersByFingerprint.Keys.ToArray();
        }
        else if (fingerprints.Length == 0 || fingerprints.Any(value => !ValidFingerprint(value)))
        {
            throw new InvalidOperationException("RetailRegisterTls:AllowedClientSha256 must contain exact SHA-256 leaf certificate fingerprints.");
        }

        var path = section["ServerCertificatePath"];
        var password = section["ServerCertificatePassword"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("RetailRegisterTls requires an absolute ServerCertificatePath and a ServerCertificatePassword.");

        var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password);
        try
        {
            if (!certificate.HasPrivateKey || !TlsCertificateUsage.IsCurrentLeafFor(certificate, TlsCertificateUsage.ServerAuth))
                throw new InvalidOperationException("RetailRegisterTls requires a current server TLS leaf certificate with a private key.");
            return new RegisterTlsEndpoint(address, port, certificate, new(fingerprints, StringComparer.OrdinalIgnoreCase),
                bindPin ? new RegisterPinCertificatePolicy(address, port, registersByFingerprint, boundRegisters, bindSessions) : RegisterPinCertificatePolicy.Disabled);
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    private static bool ValidFingerprint(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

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
