using System.Net;
using System.Security.Cryptography;
using Grpc.Core;
using Retail.Transport;

namespace Retail.Server.Access;

/// <summary>Device certificate enforcement for the PIN directory and PIN login only.</summary>
internal sealed class RegisterPinCertificatePolicy(IPAddress? address, int port,
    IReadOnlyDictionary<string, Guid> registersByFingerprint, IReadOnlySet<Guid> boundRegisters)
{
    internal static RegisterPinCertificatePolicy Disabled { get; } =
        new(null, 0, new Dictionary<string, Guid>(), new HashSet<Guid>());

    internal void Require(HttpContext context, Guid register)
    {
        if (boundRegisters.Count == 0) return;

        var local = context.Connection.LocalIpAddress;
        if (context.Connection.LocalPort != port || Normalize(local)?.Equals(Normalize(address)) != true)
        {
            // A bound terminal cannot fall back to the ordinary endpoints for PIN calls.
            if (!boundRegisters.Contains(register)) return;
        }
        else if (context.Request.IsHttps && context.Connection.ClientCertificate is { } certificate
            && TlsCertificateUsage.IsCurrentLeafFor(certificate, TlsCertificateUsage.ClientAuth)
            && registersByFingerprint.TryGetValue(certificate.GetCertHashString(HashAlgorithmName.SHA256), out var bound)
            && bound == register)
        {
            return;
        }

        throw new RpcException(new Status(StatusCode.PermissionDenied, "The client certificate is not assigned to this PIN register."));
    }

    private static IPAddress? Normalize(IPAddress? ip) => ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip;
}
