using System.Security.Claims;
using Grpc.Core;

namespace Retail.Inventory;

/// <summary>Enforces a register session's existing scope, independently of how the user signed in.</summary>
public static class RegisterSessionScope
{
    // An explicitly unscoped workplace can perform operations permitting it, subject to normal RPC roles.
    // A PIN session is never an unscoped workplace; missing or ambiguous bindings must fail closed.
    public static Guid Require(ClaimsPrincipal user, Guid requested, bool requireBound)
    {
        using var claims = user.FindAll(IRegisterReceiptAuthority.RegisterClaim).GetEnumerator();
        if (!claims.MoveNext())
        {
            if (!requireBound && !user.HasClaim(IRegisterReceiptAuthority.PinClaim, "true")) return requested;
        }
        else if (Guid.TryParseExact(claims.Current.Value, "D", out var bound) && bound != Guid.Empty &&
            bound == requested && !claims.MoveNext())
        {
            return requested;
        }

        throw new RpcException(new Status(StatusCode.PermissionDenied, "The session does not authorize this register."));
    }
}
