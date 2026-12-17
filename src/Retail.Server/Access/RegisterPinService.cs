using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Retail.Access.V1;
using Retail.Inventory;

namespace Retail.Server.Access;

internal sealed partial class AccountService
{
    [AllowAnonymous]
    public override Task<RegisterPinListReply> RegisterPinList(RegisterPinListRequest request, ServerCallContext context)
    {
        var register = ParseTerminal(request.RegisterId, request.TerminalKey);
        pinCertificatePolicy.Require(context.GetHttpContext(), register);
        return accounts.RegisterPinListAsync(register, request.TerminalKey, context.CancellationToken);
    }

    [AllowAnonymous]
    public override Task<Session> RegisterPinLogin(RegisterPinLoginRequest request, ServerCallContext context)
    {
        var register = ParseTerminal(request.RegisterId, request.TerminalKey);
        var proof = pinCertificatePolicy.Require(context.GetHttpContext(), register);
        var employee = ParseUuid(request.UserId);
        var publicKey = request.RegisterReceiptPublicKey;
        if (!IsPin(request.Pin) || publicKey.Length != 0 && (request.Manager || !IsRegisterPublicKey(publicKey.Span)))
            throw InvalidPin();
        return accounts.RegisterPinLoginAsync(register, request.TerminalKey, employee, request.Pin, request.Manager,
            publicKey.ToByteArray(), context.CancellationToken, proof);
    }

    [Authorize(Roles = "admin")]
    public override async Task<RegisterPinAdminReply> SetRegisterPin(SetRegisterPinRequest request, ServerCallContext context)
    {
        var employee = ParseUuid(request.UserId);
        if (!IsPin(request.Pin)) throw InvalidPin();
        var display = request.DisplayName.Trim();
        if (display.Length is < 1 or > 100 || display.Any(char.IsControl))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Specify a display name of up to 100 characters."));
        await accounts.ChangeRegisterPinAsync(Actor(context), employee, request.Pin, display, context.CancellationToken);
        return new RegisterPinAdminReply();
    }

    [Authorize(Roles = "admin")]
    public override async Task<RegisterPinAdminReply> RevokeRegisterPin(RevokeRegisterPinRequest request, ServerCallContext context)
    {
        await accounts.ChangeRegisterPinAsync(Actor(context), ParseUuid(request.UserId), null, "", context.CancellationToken);
        return new RegisterPinAdminReply();
    }

    [Authorize(Roles = "admin")]
    public override async Task<ProvisionRegisterTerminalReply> ProvisionRegisterTerminal(ProvisionRegisterTerminalRequest request,
        ServerCallContext context) => new()
    {
        TerminalKey = await accounts.ChangeRegisterTerminalAsync(Actor(context), TerminalForAdmin(request.RegisterId, context), true,
            context.CancellationToken)
    };

    [Authorize(Roles = "admin")]
    public override async Task<RegisterPinAdminReply> RevokeRegisterTerminal(ProvisionRegisterTerminalRequest request,
        ServerCallContext context)
    {
        await accounts.ChangeRegisterTerminalAsync(Actor(context), TerminalForAdmin(request.RegisterId, context), false, context.CancellationToken);
        return new RegisterPinAdminReply();
    }

    private static Guid TerminalForAdmin(string id, ServerCallContext context) =>
        RegisterSessionScope.Require(context.GetHttpContext().User, ParseUuid(id), requireBound: false);

    internal static bool IsPin(string pin) => pin.Length != 0 && pin.All(char.IsAsciiDigit);
    internal static bool IsTerminalKey(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigit);

    private static Guid ParseTerminal(string id, string key) =>
        IsTerminalKey(key) && Guid.TryParseExact(id, "D", out var register) && register != Guid.Empty ? register
            : throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid register terminal."));
    private static Guid ParseUuid(string id) =>
        Guid.TryParseExact(id, "D", out var parsed) && parsed != Guid.Empty ? parsed
            : throw new RpcException(new Status(StatusCode.InvalidArgument, "Specify a valid UUID."));

    private static RpcException InvalidPin() =>
        new(new Status(StatusCode.InvalidArgument, "Specify a nonempty PIN of ASCII digits and a valid register proof."));
}
