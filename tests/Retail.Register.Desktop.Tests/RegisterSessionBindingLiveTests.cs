#if REGISTER_PIN_LIVE
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Retail.Access.V1;
using Xunit;

namespace Retail.Register.Desktop.Tests;

public sealed partial class TouchTests
{
    private static async Task CheckIssuedRegisterSessionsAsync(Uri endpoint, Uri adminEndpoint, Guid register,
        Guid otherRegister, Guid legacyRegister, string terminalKey, string cashierId, string cashierPin,
        string managerId, string managerPin, CancellationToken token)
    {
        var strict = Environment.GetEnvironmentVariable("KKM_PIN_UI_MTLS_SESSION_BINDING") == "true";
        using var owner = FixtureChannel(endpoint, "RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH");
        using var other = FixtureChannel(endpoint, "KKM_PIN_UI_MTLS_SECOND_PATH");
        using var replacement = FixtureChannel(endpoint, "KKM_PIN_UI_MTLS_RENEWAL_PATH");
        using var missing = FixtureChannel(endpoint, null);
        using var ordinary = FixtureChannel(adminEndpoint, null);
        var pin = await owner.Accounts.RegisterPinLoginAsync(new()
        {
            RegisterId = register.ToString(), TerminalKey = terminalKey, UserId = cashierId, Pin = cashierPin
        }, cancellationToken: token);
        var manager = await owner.Accounts.RegisterPinLoginAsync(new()
        {
            RegisterId = register.ToString(), TerminalKey = terminalKey, UserId = managerId, Pin = managerPin, Manager = true
        }, cancellationToken: token);
        Assert.Null(pin.OfflineTicket);
        Assert.Null(manager.OfflineTicket);
        Assert.Equal(cashierId, (await Current(owner, pin)).Id);
        Assert.Equal(managerId, (await Current(owner, manager)).Id);

        await DeniedWithoutCertificate(() => Current(missing, pin));
        if (strict)
        {
            await Denied(() => Current(ordinary, pin), StatusCode.Unauthenticated);
            await Denied(() => Current(other, pin), StatusCode.Unauthenticated);
            await Denied(() => Current(replacement, pin), StatusCode.Unauthenticated);
            await Denied(() => Current(other, manager), StatusCode.Unauthenticated);
            // Same enrolled register, a newly issued leaf, a new PIN sign-in.
            var fresh = await replacement.Accounts.RegisterPinLoginAsync(new()
            {
                RegisterId = register.ToString(), TerminalKey = terminalKey, UserId = cashierId, Pin = cashierPin
            }, cancellationToken: token);
            Assert.Equal(cashierId, (await Current(replacement, fresh)).Id);
            await Denied(() => Current(owner, fresh), StatusCode.Unauthenticated);
            await Denied(() => PasswordLogin(ordinary, register, token), StatusCode.PermissionDenied);
            await Denied(() => PasswordLogin(other, register, token), StatusCode.PermissionDenied);
            await Denied(() => PasswordLogin(owner, otherRegister, token), StatusCode.PermissionDenied);
        }
        else
        {
            Assert.Equal(cashierId, (await Current(ordinary, pin)).Id);
        }

        // The existing password-scoped protocol is the one that issues a ticket.
        // PIN must not gain local offline capabilities as a side effect of this policy.
        var scoped = await PasswordLogin(owner, register, token);
        Assert.NotNull(scoped.OfflineTicket);
        var resumed = await Resume(owner, register, scoped.OfflineTicket.Token);
        Assert.Equal(scoped.User.Id, (await Current(owner, resumed)).Id);
        if (strict)
        {
            await Denied(() => Current(ordinary, resumed), StatusCode.Unauthenticated);
            await Denied(() => Current(other, resumed), StatusCode.Unauthenticated);
            await Denied(() => Resume(owner, otherRegister, scoped.OfflineTicket.Token), StatusCode.PermissionDenied);
            await Denied(() => Resume(other, register, scoped.OfflineTicket.Token), StatusCode.PermissionDenied);
            await Denied(() => Resume(ordinary, register, scoped.OfflineTicket.Token), StatusCode.PermissionDenied);
            await Denied(() => Resume(replacement, register, scoped.OfflineTicket.Token), StatusCode.Unauthenticated);
            await DeniedWithoutCertificate(() => Resume(missing, register, scoped.OfflineTicket.Token));
            if (Environment.GetEnvironmentVariable("KKM_PIN_UI_MTLS_SAVE_BOUND_FIXTURE") is { } file)
            {
                using var sink = new StreamWriter(new FileStream(file, FileMode.CreateNew));
                await sink.WriteLineAsync(pin.Token);
                await sink.WriteLineAsync(scoped.OfflineTicket.Token);
                await sink.WriteLineAsync(scoped.User.Id);
            }
        }
        else
        {
            var ordinaryResumed = await Resume(ordinary, register, scoped.OfflineTicket.Token);
            Assert.Equal(scoped.User.Id, (await Current(ordinary, ordinaryResumed)).Id);
        }

        var admin = await PasswordLogin(ordinary, null, token);
        Assert.Contains("admin", (await Current(ordinary, admin)).Roles);
        var legacy = await PasswordLogin(ordinary, legacyRegister, token);
        var legacyResume = await Resume(ordinary, legacyRegister, legacy.OfflineTicket.Token);
        Assert.Equal(legacy.User.Id, (await Current(ordinary, legacyResume)).Id);

        async Task<User> Current(TlsFixture fixture, Session session) =>
            await fixture.Accounts.GetCurrentUserAsync(new(), Headers(session.Token), cancellationToken: token);
        async Task<Session> Resume(TlsFixture fixture, Guid scope, string ticket) =>
            await fixture.Accounts.ResumeRegisterSessionAsync(new() { RegisterId = scope.ToString(), Token = ticket },
                cancellationToken: token);
    }

    private static async Task CheckRegisterBindingDowngradeAsync(Uri endpoint, Uri adminEndpoint, string path,
        CancellationToken token)
    {
        var facts = await File.ReadAllLinesAsync(path, token);
        Assert.Equal(3, facts.Length);
        using var owner = FixtureChannel(endpoint, "RETAIL_REGISTER_CLIENT_CERTIFICATE_PATH");
        using var ordinary = FixtureChannel(adminEndpoint, null);
        var register = Guid.ParseExact(ReadFixtureSetting("KKM_PIN_UI_MTLS_BOUND_REGISTER_ID"), "D");
        foreach (var client in new[] { owner.Accounts, ordinary.Accounts })
        {
            await Denied(async () => await client.GetCurrentUserAsync(new(), Headers(facts[0]), cancellationToken: token),
                StatusCode.Unauthenticated);
            await Denied(async () => await client.ResumeRegisterSessionAsync(new() { RegisterId = register.ToString(), Token = facts[1] },
                cancellationToken: token), StatusCode.Unauthenticated);
        }
        var fresh = await PasswordLogin(ordinary, register, token);
        Assert.Equal(facts[2], (await ordinary.Accounts.GetCurrentUserAsync(new(), Headers(fresh.Token), cancellationToken: token)).Id);
    }

    private static async Task<Session> PasswordLogin(TlsFixture fixture, Guid? register, CancellationToken token) =>
        await fixture.Accounts.LoginAsync(new()
        {
            Login = ReadFixtureSetting("RetailAdmin__Login"), Password = ReadFixtureSetting("RetailAdmin__Password"),
            RegisterId = register?.ToString() ?? ""
        }, cancellationToken: token);

    private static Metadata Headers(string bearer) => new() { { "authorization", "Bearer " + bearer } };

    private static async Task Denied(Func<Task> call, StatusCode code) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<RpcException>(call)).StatusCode);

    private static async Task DeniedWithoutCertificate(Func<Task> call)
    {
        var refusal = await Assert.ThrowsAsync<RpcException>(call);
        Assert.True(refusal.StatusCode is StatusCode.Unavailable or StatusCode.Internal);
    }

    private static TlsFixture FixtureChannel(Uri endpoint, string? certificateSetting)
    {
        var certificate = certificateSetting is null ? null : X509CertificateLoader.LoadPkcs12FromFile(
            ReadFixtureSetting(certificateSetting), ReadFixtureSetting("RETAIL_REGISTER_CLIENT_CERTIFICATE_PASSWORD"),
            X509KeyStorageFlags.EphemeralKeySet);
        var http = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (certificate is not null) http.SslOptions.ClientCertificates = new X509Certificate2Collection(certificate);
        var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { HttpHandler = http });
        return new TlsFixture(channel, certificate);
    }

    private sealed class TlsFixture(GrpcChannel channel, X509Certificate2? certificate) : IDisposable
    {
        internal Accounts.AccountsClient Accounts { get; } = new(channel);
        public void Dispose()
        {
            channel.Dispose();
            certificate?.Dispose();
        }
    }
}
#endif
