using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;

namespace Retail.Register;

public sealed record PinEmployee(string Id, string DisplayName, IReadOnlyList<string> Roles);

public sealed partial class RegisterSession
{
    public static Task<IReadOnlyList<PinEmployee>> ListPinEmployeesAsync(Uri endpoint, Guid registerId,
        string terminalKey, CancellationToken token) =>
        ListPinEmployeesAsync(endpoint, registerId, terminalKey, token, null);

    public static async Task<IReadOnlyList<PinEmployee>> ListPinEmployeesAsync(Uri endpoint, Guid registerId,
        string terminalKey, CancellationToken token, RegisterClientCertificate? certificate)
    {
        using var channel = PinChannel(endpoint, certificate);
        var directory = await new Accounts.AccountsClient(channel).RegisterPinListAsync(new RegisterPinListRequest
        {
            RegisterId = registerId.ToString(), TerminalKey = terminalKey
        }, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        return directory.Employees.Select(e => new PinEmployee(e.Id, e.DisplayName, e.Roles.ToArray())).ToArray();
    }

    public static Task<RegisterSession> LoginWithPinAsync(Uri endpoint, Guid registerId, string terminalKey,
        string employeeId, string pin, CancellationToken token) =>
        LoginWithPinAsync(endpoint, registerId, terminalKey, employeeId, pin, token, null);

    public static Task<RegisterSession> LoginWithPinAsync(Uri endpoint, Guid registerId, string terminalKey,
        string employeeId, string pin, CancellationToken token, RegisterClientCertificate? certificate) =>
        LoginWithRegisterPinAsync(endpoint, registerId, terminalKey, employeeId, pin, manager: false, token, certificate);

    public static Task<RegisterSession> LoginManagerWithPinAsync(Uri endpoint, Guid registerId, string terminalKey,
        string employeeId, string pin, CancellationToken token) =>
        LoginManagerWithPinAsync(endpoint, registerId, terminalKey, employeeId, pin, token, null);

    public static Task<RegisterSession> LoginManagerWithPinAsync(Uri endpoint, Guid registerId, string terminalKey,
        string employeeId, string pin, CancellationToken token, RegisterClientCertificate? certificate) =>
        LoginWithRegisterPinAsync(endpoint, registerId, terminalKey, employeeId, pin, manager: true, token, certificate);

    private static async Task<RegisterSession> LoginWithRegisterPinAsync(Uri endpoint, Guid registerId, string terminalKey,
        string employee, string pin, bool manager, CancellationToken token, RegisterClientCertificate? certificate)
    {
        if (pin.Length == 0 || !pin.All(char.IsAsciiDigit))
            throw new ArgumentException("Введите PIN: только цифры от 0 до 9.", nameof(pin));
        var channel = PinChannel(endpoint, certificate);
        try
        {
            using var receiptKey = manager ? null : ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var result = await new Accounts.AccountsClient(channel).RegisterPinLoginAsync(new RegisterPinLoginRequest
            {
                RegisterId = registerId.ToString(), TerminalKey = terminalKey, UserId = employee,
                Pin = pin, Manager = manager, RegisterReceiptPublicKey = receiptKey is null ? ByteString.Empty
                    : ByteString.CopyFrom(receiptKey.ExportSubjectPublicKeyInfo())
            }, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);
            if (result.Token.Length == 0 || result.User is null || result.User.Id != employee
                || !result.User.Roles.SequenceEqual(new[] { manager ? "manager" : "cashier" })
                || result.OfflineTicket is not null || !manager && !Guid.TryParseExact(result.RegisterReceiptKeyId, "D", out _))
                throw new RpcException(new Status(StatusCode.Unauthenticated, "The server did not confirm the requested PIN session."));
            return new RegisterSession(channel, endpoint.GetLeftPart(UriPartial.Authority), result,
                registerId, receiptKey?.ExportPkcs8PrivateKey(), pinManager: manager);
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    public async Task SetRegisterPinAsync(string employeeId, string displayName, string pin, CancellationToken token) =>
        await _accounts.SetRegisterPinAsync(new SetRegisterPinRequest { UserId = employeeId, DisplayName = displayName, Pin = pin },
            Headers, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);

    public async Task RevokeRegisterPinAsync(string employeeId, CancellationToken token) =>
        await _accounts.RevokeRegisterPinAsync(new RevokeRegisterPinRequest { UserId = employeeId }, Headers,
            deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);

    public async Task<string> ProvisionRegisterTerminalAsync(Guid registerId, CancellationToken token) =>
        (await _accounts.ProvisionRegisterTerminalAsync(new ProvisionRegisterTerminalRequest { RegisterId = registerId.ToString() },
            Headers, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false)).TerminalKey;

    public async Task RevokeRegisterTerminalAsync(Guid registerId, CancellationToken token) =>
        await _accounts.RevokeRegisterTerminalAsync(new ProvisionRegisterTerminalRequest { RegisterId = registerId.ToString() },
            Headers, deadline: ConnectionDeadline(), cancellationToken: token).ResponseAsync.ConfigureAwait(false);

    public async Task SignOutPinAsync(CancellationToken token)
    {
        if (_headers is null) return;
        try
        {
            await _accounts.LogoutAsync(new LogoutRequest(), Headers, deadline: ConnectionDeadline(),
                cancellationToken: token).ResponseAsync.ConfigureAwait(false);
        }
        finally
        {
            _headers = null;
            IsOffline = true;
        }
    }

    private static GrpcChannel PinChannel(Uri endpoint, RegisterClientCertificate? certificate)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0
            || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/"
            || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback))
            throw new ArgumentException("Укажите адрес HTTPS или локальный адрес HTTP.");
        if (certificate is not null && endpoint.Scheme != "https")
            throw new InvalidDataException("Сертификат кассы требует адрес HTTPS.");
        var handler = certificate?.CreateHandler() ?? new SocketsHttpHandler { AllowAutoRedirect = false };
        try
        {
            return GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }
}
