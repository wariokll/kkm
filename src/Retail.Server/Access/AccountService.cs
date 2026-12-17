using System.Security.Claims;
using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Access.V1;

namespace Retail.Server.Access;

internal sealed partial class AccountService(AccountStore accounts, RegisterPinCertificatePolicy pinCertificatePolicy) : Accounts.AccountsBase
{
    [AllowAnonymous]
    public override async Task<Session> Login(LoginRequest request, ServerCallContext context)
    {
        var login = request.Login.ToLowerInvariant();
        Guid? register = null;
        if (request.RegisterId.Length != 0)
        {
            if (!Guid.TryParseExact(request.RegisterId, "D", out var id) || id == Guid.Empty)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Provide a register UUID."));
            }

            register = id;
        }

        var publicKey = request.RegisterReceiptPublicKey;
        if (publicKey.Length != 0 && (register is null || !IsRegisterPublicKey(publicKey.Span)))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Provide a P-256 receipt public key for the register."));
        }

        var proof = register is { } scope ? pinCertificatePolicy.RequireSessionProof(context.GetHttpContext(), scope) : null;
        var result = IsLogin(login) && request.Password.Length <= 128
            ? await accounts.LoginAsync(login, request.Password, register, publicKey.ToByteArray(), context.CancellationToken, proof)
            : null;
        return result ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid login or password."));
    }

    private static bool IsRegisterPublicKey(ReadOnlySpan<byte> key)
    {
        if (key.Length > 128)
        {
            return false;
        }

        try
        {
            using var publicKey = ECDsa.Create();
            publicKey.ImportSubjectPublicKeyInfo(key, out var length);
            return length == key.Length && publicKey.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7";
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    [AllowAnonymous]
    public override async Task<Session> ResumeRegisterSession(ResumeRegisterSessionRequest request, ServerCallContext context)
    {
        Session? result = null;
        if (Guid.TryParseExact(request.RegisterId, "D", out var register) && register != Guid.Empty
            && request.Token.Length == 64 && request.Token.All(char.IsAsciiHexDigit))
        {
            var proof = pinCertificatePolicy.RequireSessionProof(context.GetHttpContext(), register);
            result = await accounts.ResumeRegisterAsync(register, request.Token, context.CancellationToken, proof);
        }
        return result ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "The offline register ticket is invalid or expired."));
    }

    [Authorize]
    public override async Task<LogoutReply> Logout(LogoutRequest request, ServerCallContext context)
    {
        var bearer = RetailTokenHandler.ReadToken(context.GetHttpContext().Request);
        await accounts.LogoutAsync(bearer!, context.CancellationToken);
        return new LogoutReply();
    }

    [Authorize(Roles = "admin")]
    public override Task<User> CreateUser(CreateUserRequest request, ServerCallContext context)
    {
        var login = request.Login.ToLowerInvariant();
        var roles = request.Roles.Distinct(StringComparer.Ordinal).ToArray();
        if (!IsLogin(login) || !IsNewPassword(request.Password) || !ValidRoles(roles))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "Provide a login, a password of 12–128 characters and at least one valid role."));
        }

        var source = request.SourceSystem.Length == 0 && request.SourceId.Length == 0
            ? null
            : Source(request.SourceSystem, request.SourceId);
        return accounts.CreateUserAsync(Actor(context), login, request.Password, roles, source, context.CancellationToken);
    }

    [Authorize]
    public override async Task<User> GetCurrentUser(GetCurrentUserRequest request, ServerCallContext context)
    {
        var bearer = RetailTokenHandler.ReadToken(context.GetHttpContext().Request);
        return (await accounts.FindSessionAsync(bearer!, context.CancellationToken))?.User
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "The session is invalid or expired."));
    }

    [Authorize(Roles = "admin")]
    public override async Task<User> FindUserByLogin(FindUserByLoginRequest request, ServerCallContext context)
    {
        var login = request.Login.ToLowerInvariant();
        if (!IsLogin(login))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Provide a valid login."));
        }

        return await accounts.FindByLoginAsync(login, context.CancellationToken)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "The user login does not exist."));
    }

    [Authorize(Roles = "admin")]
    public override Task<User> SetUserRoles(SetUserRolesRequest request, ServerCallContext context)
    {
        if (!Guid.TryParseExact(request.UserId, "D", out var id)
            || !ValidRoles(request.Roles) || !ValidRoles(request.ExpectedRoles))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "Provide a user UUID, valid new roles and the previously read roles."));
        }

        return accounts.SetRolesAsync(Actor(context), id, CanonicalRoles(request.Roles), CanonicalRoles(request.ExpectedRoles),
            context.CancellationToken);
    }

    [Authorize(Roles = "admin")]
    public override async Task<User> FindUserBySource(FindUserBySourceRequest request, ServerCallContext context)
    {
        var result = await accounts.FindBySourceAsync(Source(request.SourceSystem, request.SourceId), context.CancellationToken);
        return result ?? throw new RpcException(new Status(StatusCode.NotFound, "The user source key does not exist."));
    }

    internal static bool IsLogin(string login) => login.Length is >= 3 and <= 48
        && login.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    internal static bool IsNewPassword(string password) =>
        password.Length is >= 12 and <= 128 && !string.IsNullOrWhiteSpace(password);

    private static Guid Actor(ServerCallContext context) =>
        Guid.Parse(context.GetHttpContext().User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static bool ValidRoles(IReadOnlyCollection<string> roles) => roles.Count > 0
        && roles.All(role => role is "admin" or "cashier" or "stock_clerk" or "accountant" or "manager");

    private static string[] CanonicalRoles(IEnumerable<string> roles) =>
        roles.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static UserSource Source(string system, string id)
    {
        if (string.IsNullOrWhiteSpace(system) || system.Length > 80 || system.Contains('\0')
            || string.IsNullOrWhiteSpace(id) || id.Length > 160 || id.Contains('\0'))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "Provide both source_system and source_id, at most 80 and 160 characters respectively."));
        }

        return new UserSource(system, id);
    }
}
