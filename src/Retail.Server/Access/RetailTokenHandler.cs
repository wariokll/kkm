using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Retail.Inventory;

namespace Retail.Server.Access;

internal sealed class RetailTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, AccountStore accounts, RegisterPinCertificatePolicy certificatePolicy) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "RetailSession";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var bearer = ReadToken(Request);
        if (bearer is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (await accounts.FindSessionAsync(bearer, Context.RequestAborted) is not { } session)
        {
            return AuthenticateResult.Fail("The session is invalid or expired.");
        }

        if (!certificatePolicy.AcceptSession(Context, session.Register, session.Certificate))
            return AuthenticateResult.Fail("The register session requires its enrolled client certificate.");

        var user = session.User;
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.Login)
        };
        if (session.Register is { } register)
        {
            claims.Add(new Claim(IRegisterReceiptAuthority.RegisterClaim, register.ToString()));
        }
        if (session.IsPin) claims.Add(new Claim(IRegisterReceiptAuthority.PinClaim, "true"));
        claims.AddRange(user.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    internal static string? ReadToken(HttpRequest request) =>
        AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header)
        && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
        && header.Parameter is { Length: 64 } token
        ? token
        : null;
}
