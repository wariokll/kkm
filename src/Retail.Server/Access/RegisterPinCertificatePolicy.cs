using System.Net;
using System.Security.Cryptography;
using Grpc.Core;
using Retail.Transport;

namespace Retail.Server.Access;

/// <summary>Device proof for PIN and, when explicitly enabled, scoped register sessions.</summary>
internal sealed class RegisterPinCertificatePolicy(IPAddress? address, int port,
    IReadOnlyDictionary<string, Guid> registersByFingerprint, IReadOnlySet<Guid> boundRegisters,
    bool bindRegisterSessions = false)
{
    internal static RegisterPinCertificatePolicy Disabled { get; } =
        new(null, 0, new Dictionary<string, Guid>(), new HashSet<Guid>());

    internal string? Require(HttpContext context, Guid register)
    {
        if (boundRegisters.Count == 0) return null;
        if (!OnDedicatedListener(context) && !boundRegisters.Contains(register)) return null;
        var proof = ValidatedLeaf(context, register) ?? throw CertificateRequired();
        return bindRegisterSessions ? proof : null;
    }

    /// <summary>Returns the leaf to persist at issuance or renewal, not a claim from the client.</summary>
    internal string? RequireSessionProof(HttpContext context, Guid register) =>
        NeedsSessionProof(context, register) ? ValidatedLeaf(context, register) ?? throw CertificateRequired() : null;

    internal bool AcceptSession(HttpContext context, Guid? register, string? issuedLeaf)
    {
        // Unscoped sessions and unrelated registers stay compatible. Never convert a
        // previously bound session into an unbound one after a configuration change.
        if (register is not { } id || !NeedsSessionProof(context, id))
            return issuedLeaf is null;
        return issuedLeaf is not null &&
            string.Equals(issuedLeaf, ValidatedLeaf(context, id), StringComparison.Ordinal);
    }

    private bool NeedsSessionProof(HttpContext context, Guid register) =>
        bindRegisterSessions && (boundRegisters.Contains(register) || OnDedicatedListener(context));

    private bool OnDedicatedListener(HttpContext context) => context.Connection.LocalPort == port &&
        Normalize(context.Connection.LocalIpAddress)?.Equals(Normalize(address)) == true;

    private string? ValidatedLeaf(HttpContext context, Guid register)
    {
        if (!OnDedicatedListener(context) || !context.Request.IsHttps ||
            context.Connection.ClientCertificate is not { } certificate ||
            !TlsCertificateUsage.IsCurrentLeafFor(certificate, TlsCertificateUsage.ClientAuth))
            return null;
        // The listener has already performed mandatory TLS client certificate
        // validation. Read its actual certificate, never forwarded headers.
        var fingerprint = Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
        return registersByFingerprint.TryGetValue(fingerprint, out var bound) && bound == register ? fingerprint : null;
    }

    private static RpcException CertificateRequired() => new(new Status(StatusCode.PermissionDenied,
        "The client certificate is not assigned to this register on the dedicated TLS listener."));

    private static IPAddress? Normalize(IPAddress? ip) => ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip;
}
